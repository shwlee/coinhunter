using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Execution.Host.Services;

internal sealed record PrivateGameReceipt(FinalExecutionResult Result, string Digest)
{
    public static async Task<PrivateGameReceipt?> Read(string root, ExecutionRequest request, CancellationToken token = default)
    {
        var path = Path.Combine(root, GameRecordIngestion.JournalDirectory, request.MatchId + ".result.json");
        if (!File.Exists(path)) return null;
        var bytes = await File.ReadAllBytesAsync(path, token);
        var envelope = JsonNode.Parse(bytes) as JsonObject ?? throw new InvalidDataException("Invalid private receipt.");
        if (envelope.Int("contractVersion") != Protocol.Version || envelope.Text("matchId") != request.MatchId.ToString())
            throw new InvalidDataException("Private receipt identity does not match.");
        var result = envelope["payload"]?.Deserialize<FinalExecutionResult>(Protocol.JsonOptions)
            ?? throw new InvalidDataException("Missing private receipt payload.");
        ContractValidation.FinalResult(result, request, privateTiming: true);
        return new(result, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    public static bool SameScore(FinalExecutionResult left, FinalExecutionResult right) =>
        left.Outcome == right.Outcome && left.Reason == right.Reason &&
        left.Scores.OrderBy(s => s.PlayerId).SequenceEqual(right.Scores.OrderBy(s => s.PlayerId));

    public static bool RecoveryFailure(FinalExecutionResult result) =>
        result.Outcome == "failed" && result.Reason is "execution-host-restarted" or "runtime-failure" or "recording-recovery-failed";

    public static bool ManagerOverride(FinalExecutionResult result) =>
        result.Outcome == "failed" && result.Reason is "resource-memory-limit" or "resource-cleanup-unconfirmed";

    // A durable score event can outlive the receipt's atomic rename. Preserve
    // its score for recovery, but let ingestion certify timing only with a
    // complete receipt and matching call ledger.
    public static FinalExecutionResult? RecoverScore(ExecutionRequest request, JournalRecovery.Recovery recovery)
    {
        if (recovery.Finished is not { } finish || finish["game"] is not JsonObject game ||
            game.Text("status") != "finished" || game.Text("reason") != "coins-collected" ||
            game["players"] is not JsonArray players) return null;
        var scores = players.Select(player => new ParticipantScore(player.Int("id", -1), player.Int("score", -1))).ToArray();
        var recording = recovery.Recording.Deserialize<RecordingReference>(Protocol.JsonOptions)!;
        var result = new FinalExecutionResult
        {
            ContractVersion = Protocol.Version, MatchId = request.MatchId, ResultVersion = 1,
            Outcome = "finished", Reason = "coins-collected", Scores = scores,
            Snapshot = JsonSerializer.SerializeToElement(new { sequence = 1, game, logs = Array.Empty<object>() }, Protocol.JsonOptions),
            Recording = recording with { ReceiptStatus = "recovered-score" }
        };
        try
        {
            ContractValidation.FinalResult(result, request, privateTiming: true);
            try
            {
                var timing = finish["officialTiming"]?.Deserialize<ParticipantOfficialTiming[]>(Protocol.JsonOptions);
                var withTiming = result with { OfficialTiming = timing };
                ContractValidation.FinalResult(withTiming, request, privateTiming: true);
                return withTiming;
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or InvalidOperationException) { return result; }
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
