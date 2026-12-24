using System.Security.Cryptography;
using System.Text.Json;
using CoinHunter.Contracts;
using Microsoft.Extensions.Configuration;

namespace CoinHunter.Infrastructure.Storage;

public sealed record GameRegistration(ExecutionRequest Request, DateTimeOffset CreatedAt);
public sealed record GameParticipant(ParticipantRequest Participant, string? Role = null, JsonElement? Runner = null,
    JsonElement? Artifact = null, string? InitializationFailure = null);
public sealed record GameExecutionEnvironment(string? EngineVersion, string? OperatingSystem, string? Architecture,
    int? LogicalProcessors, long? MemoryBytes, string? HostIdentity, string? NodeVersion = null);
public sealed record GameProgress(string State, double? StartedEventMs = null, double? FinishedEventMs = null,
    DateTimeOffset? StartedAt = null, DateTimeOffset? EndedAt = null,
    GameExecutionEnvironment? Environment = null, string? RandomSeed = null);
public sealed record GameJournalEntry(long Sequence, string Digest, string EventType);
public sealed record GameTurn(int PlayerId, int Turn, long LastSequence, bool Jump, int Position, string State,
    long? CallId = null, string? ActionType = null, int? Destination = null, int? ScoreAfter = null,
    int? ScoreDelta = null, double? StartedMs = null, double? CompletedMs = null);
public sealed record GameMoveCall(int PlayerId, Guid RunId, long CallId, int Turn, long LastSequence,
    long? DispatchSequence, string Outcome, Guid? InstanceId = null, bool? Invoked = null, long? ElapsedNs = null,
    long? ClockFrequencyHz = null, double? ExecutionMs = null, long? SettlementSequence = null, bool Late = false);
public sealed record GameRecordBatch(GameJournalEntry[] Entries, GameParticipant[] Participants, GameTurn[] Turns,
    GameMoveCall[] Calls, GameProgress? Progress = null);
public sealed record GameIngestionSeal(long Sequence, string ReceiptDigest, long JournalBytes, DateTimeOffset JournalWriteTime);
public sealed record GameIngestionState(string Status, string? ErrorCode, string? Message, DateTimeOffset UpdatedAt,
    GameIngestionSeal? Seal = null, bool ScoreVerified = false);
public sealed record GameStoredResult(FinalExecutionResult Result, string Verification, DateTimeOffset FinalizedAt,
    Guid? NotificationId, GameIngestionState? Ingestion = null);
public sealed record GameParticipantResult(int PlayerId, int Score, ParticipantOfficialTiming? Timing);
public sealed record GameRecordHeader(GameRegistration Registration, GameProgress Progress,
    GameParticipant[] Participants, long Checkpoint, GameStoredResult? Result, GameIngestionState? Ingestion = null);
public sealed record GameRecordSummary(Guid ExecutionId, DateTimeOffset CreatedAt, string State,
    string MapId, long Checkpoint, string? Verification, GameIngestionState? Ingestion = null);
public sealed record GameResultNotification(Guid NotificationId, Guid ExecutionId, int ResultVersion, DateTimeOffset CreatedAt);

// The execution host owns this contract. Projection batches and result receipts
// use the same execution identity regardless of the selected storage adapter.
public interface IGameRecordStore : IAsyncDisposable
{
    Task VerifyAsync(CancellationToken token = default);
    Task RegisterAsync(GameRegistration registration, CancellationToken token = default);
    Task<GameRecordHeader?> GetAsync(Guid executionId, CancellationToken token = default);
    Task<Guid?> FindExecutionByRequestAsync(Guid requestId, CancellationToken token = default);
    Task<GameRecordSummary[]> ListAsync(string? state, int offset = 0, int limit = 100, CancellationToken token = default);
    Task ApplyAsync(Guid executionId, GameRecordBatch batch, CancellationToken token = default);
    IAsyncEnumerable<GameJournalEntry> ReadJournalAsync(Guid executionId, CancellationToken token = default);
    Task<GameTurn[]> TurnsAsync(Guid executionId, int playerId, int afterTurn = 0, int limit = 100, CancellationToken token = default);
    Task<GameMoveCall[]> CallsAsync(Guid executionId, int playerId, long afterCall = 0, int limit = 100, CancellationToken token = default);
    Task<GameStoredResult?> ResultAsync(Guid executionId, int version, CancellationToken token = default);
    Task<GameStoredResult> StoreResultAsync(FinalExecutionResult result, bool verify, CancellationToken token = default, GameIngestionState? ingestion = null);
    Task SetIngestionAsync(Guid executionId, GameIngestionState ingestion, CancellationToken token = default);
    Task<GameResultNotification[]> PendingNotificationsAsync(int limit = 100, CancellationToken token = default, bool tournamentOnly = false);
    Task AcknowledgeNotificationAsync(GameResultNotification notification, CancellationToken token = default);
}

public static class GameStorage
{
    public static string Mode(IConfiguration configuration) => configuration["Backend:GameStore"] switch
    {
        null or "" or "file" => "file",
        "postgresql" => "postgresql",
        _ => throw new ServiceFault(503, "Backend:GameStore는 file 또는 postgresql이어야 합니다.", "game_storage_config")
    };

    public static string ConnectionString(IConfiguration configuration) =>
        configuration.GetConnectionString("Games") is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ServiceFault(503, "ConnectionStrings:Games 연결 문자열을 설정하세요.", "game_database_config");

    public static IGameRecordStore Create(IConfiguration configuration, StorageSettings settings) =>
        Mode(configuration) == "postgresql" ? new PostgreSqlGameRecordStore(ConnectionString(configuration)) :
            new FileGameRecordStore(Path.Combine(settings.ExecutionRoot, "game-record-store"));
}

internal static class GameRecordValidation
{
    public static string? EffectiveVerification(string? verification, GameIngestionState? ingestion) =>
        verification == "verified" && ingestion?.Status != "complete" ? "unverified" : verification;

    public static GameStoredResult? WithIngestion(GameStoredResult? result, GameIngestionState? ingestion)
    {
        if (result is null) return null;
        string verification = EffectiveVerification(result.Verification, ingestion)!;
        return result with
        {
            Verification = verification,
            NotificationId = verification == "verified" ? result.NotificationId : null,
            Ingestion = ingestion
        };
    }

    public static GameIngestionState? ResultIngestion(bool verify, GameIngestionState? ingestion) =>
        verify ? (ingestion ?? new("complete", null, null, DateTimeOffset.UtcNow)) with { ScoreVerified = true } : ingestion;

    public static void Ingestion(GameIngestionState state)
    {
        if (state.Status is not ("pending" or "retrying" or "recording-error" or "recording-unverified" or "complete") ||
            state.UpdatedAt == default || state.ErrorCode?.Length > 80 || state.Message?.Length > 500 ||
            state.Seal is { } seal && (state.Status != "complete" || seal.Sequence < 0 || seal.JournalBytes < 0 ||
                !CSharpArtifactKeys.Valid(seal.ReceiptDigest) || seal.JournalWriteTime == default))
            throw Invalid("Invalid game ingestion status.");
    }
    public static void ListPage(string? state, int offset, int limit)
    {
        if (state is not (null or "accepted" or "prepared" or "running" or "finished" or "aborted" or "failed") ||
            offset < 0 || limit is < 1 or > 200)
            throw new ServiceFault(400, "경기 기록 조회 조건을 확인하세요.");
    }
    public static string Fingerprint(ExecutionRequest request) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Protocol.JsonOptions))).ToLowerInvariant();

    public static bool Same<T>(T left, T right) => JsonElement.DeepEquals(
        JsonSerializer.SerializeToElement(left, Protocol.JsonOptions), JsonSerializer.SerializeToElement(right, Protocol.JsonOptions));

    public static void Register(GameRegistration registration)
    {
        // The current engine request contract also admits C# executions. Future
        // event/ladder scopes will extend that contract before using this store.
        ContractValidation.Execution(registration.Request, allowCSharpCandidate: true);
        if (registration.CreatedAt == default) throw Invalid("Missing creation time.");
    }

    public static void Page(Guid id, int player, long after, int limit)
    {
        if (id == Guid.Empty || player is < 0 or > 3 || after < 0 || limit is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(limit), "Invalid game record page.");
    }

    public static void Batch(ExecutionRequest request, GameRecordBatch batch)
    {
        if (batch.Entries.Length is < 1 or > 1024) throw Invalid("Invalid journal batch size.");
        long first = batch.Entries[0].Sequence, last = batch.Entries[^1].Sequence;
        if (first <= 0 || last > OfficialCallTiming.MaxSafeInteger) throw Invalid("Invalid journal sequence.");
        for (int i = 0; i < batch.Entries.Length; i++)
        {
            var entry = batch.Entries[i];
            if (entry.Sequence != first + i || !CSharpArtifactKeys.Valid(entry.Digest) ||
                string.IsNullOrWhiteSpace(entry.EventType) || entry.EventType.Length > 64)
                throw Invalid("Invalid journal entry.");
        }
        var players = request.Participants.ToDictionary(p => p.PlayerId);
        if (batch.Participants.Select(p => p.Participant.PlayerId).Distinct().Count() != batch.Participants.Length ||
            batch.Turns.Select(t => (t.PlayerId, t.Turn)).Distinct().Count() != batch.Turns.Length ||
            batch.Calls.Select(c => (c.RunId, c.CallId)).Distinct().Count() != batch.Calls.Length)
            throw Invalid("Duplicate projection key.");
        foreach (var participant in batch.Participants)
            if (!players.TryGetValue(participant.Participant.PlayerId, out var original) ||
                !Same(original, participant.Participant) || participant.Role?.Length > 32 ||
                participant.InitializationFailure is { } failure &&
                (request.Tournament is null || original.Tournament?.SubmissionId is null ||
                    !ContractValidation.InitializationFailure(failure) || participant.Runner is not null))
                throw Invalid("Participant projection does not match request.");
        int size = request.Map.Tiles.Length;
        foreach (var turn in batch.Turns)
            if (!players.ContainsKey(turn.PlayerId) || turn.Turn <= 0 || turn.LastSequence < first || turn.LastSequence > last ||
                turn.Position < 0 || turn.Position >= size || turn.Destination is < 0 || turn.Destination >= size ||
                turn.CallId is <= 0 or > OfficialCallTiming.MaxSafeInteger ||
                turn.Jump && turn.CallId is not null || turn.ScoreAfter is < 0 || turn.ScoreDelta is < 0 ||
                turn.State is not ("requested" or "moving" or "completed" or "unavailable" or "failed"))
                throw Invalid("Invalid turn projection.");
        foreach (var call in batch.Calls)
        {
            if (!players.TryGetValue(call.PlayerId, out var participant) || participant.RunId != call.RunId ||
                call.Turn <= 0 || call.CallId is <= 0 or > OfficialCallTiming.MaxSafeInteger || call.LastSequence < first || call.LastSequence > last ||
                call.DispatchSequence is <= 0 || call.DispatchSequence > call.LastSequence ||
                call.DispatchSequence is null && call.SettlementSequence is null ||
                call.SettlementSequence is <= 0 ||
                call.SettlementSequence < call.DispatchSequence || call.SettlementSequence > call.LastSequence ||
                (call.SettlementSequence ?? call.DispatchSequence) != call.LastSequence ||
                (call.SettlementSequence is null) != (call.Outcome == "dispatched") ||
                string.IsNullOrWhiteSpace(call.Outcome) || call.Outcome.Length > 64 ||
                call.ElapsedNs is < 0 or > OfficialCallTiming.MaxSafeInteger || call.ClockFrequencyHz is <= 0 or > OfficialCallTiming.MaxSafeInteger ||
                call.ElapsedNs is not null && call.Invoked != true || call.Invoked is not null && call.ClockFrequencyHz is null ||
                call.Invoked is null && call.ClockFrequencyHz is not null ||
                call.ExecutionMs is { } ms && (!double.IsFinite(ms) || ms < 0))
                throw Invalid("Invalid call projection.");
            if (call.Invoked is { } invoked && call.ClockFrequencyHz is { } frequency && call.ExecutionMs is { } elapsed &&
                !new OfficialCallTiming(invoked, call.ElapsedNs, frequency).ValidFor(elapsed, call.Outcome is "ok" or "invalid-result"))
                throw Invalid("Invalid call timing.");
        }
        if (batch.Progress is { } progress && progress.State is not ("accepted" or "prepared" or "running" or "finished" or "aborted" or "failed"))
            throw Invalid("Invalid execution status.");
    }

    public static bool AlreadyApplied(long checkpoint, GameRecordBatch batch)
    {
        if (batch.Entries[^1].Sequence <= checkpoint) return true;
        if (batch.Entries[0].Sequence != checkpoint + 1) throw Invalid("Journal checkpoint mismatch.");
        return false;
    }

    public static void TurnUpdate(GameTurn previous, GameTurn next)
    {
        if (next.LastSequence <= previous.LastSequence || previous.Jump != next.Jump ||
            previous.Position != next.Position || previous.CallId is not null && next.CallId != previous.CallId ||
            previous.State is "completed" or "failed" or "unavailable")
            throw Invalid("Turn projection conflict.");
    }

    public static void CallUpdate(GameMoveCall previous, GameMoveCall next)
    {
        if (next.LastSequence <= previous.LastSequence || previous.PlayerId != next.PlayerId ||
            previous.Turn != next.Turn || previous.DispatchSequence != next.DispatchSequence ||
            previous.SettlementSequence is not null)
            throw Invalid("Call projection conflict.");
    }

    public static GameParticipantResult[] ParticipantResults(FinalExecutionResult result) =>
        result.Scores.Select(score => new GameParticipantResult(score.PlayerId, score.Score,
            result.OfficialTiming?.SingleOrDefault(t => t.PlayerId == score.PlayerId))).ToArray();

    public static void NewResultVersion(GameStoredResult? previous, FinalExecutionResult result, bool verify)
    {
        if (previous is null && result.ResultVersion == 1) return;
        // A repaired historical false failure gets a new immutable result.
        // Engine receipts and browser results keep their original version 1.
        if (previous is { Verification: "imported", Result.Outcome: "failed" } &&
            previous.Result.Reason is "execution-host-restarted" or "runtime-failure" or "recording-recovery-failed" &&
            (verify || result.Recording.ReceiptStatus == "recovered-score") &&
            result.Outcome == "finished" && result.ResultVersion == previous.Result.ResultVersion + 1)
            return;
        if (previous is { Verification: "imported", Result.Outcome: "finished", Result.Recording.ReceiptStatus: "recovered-score" } &&
            verify && result.Outcome == "finished" && result.ResultVersion == previous.Result.ResultVersion + 1 &&
            previous.Result.Scores.OrderBy(s => s.PlayerId).SequenceEqual(result.Scores.OrderBy(s => s.PlayerId)))
            return;
        throw Invalid("Invalid new result version.");
    }

    public static void VerifyResult(ExecutionRequest request, FinalExecutionResult result, long checkpoint,
        IReadOnlyDictionary<int, (long Invoked, long Measured, long Unknown, long Ns)> totals,
        IReadOnlyDictionary<int, int> scores, bool verify, bool verifyScore = false)
    {
        if (result.ResultVersion < 1) throw Invalid("Invalid result version.");
        ContractValidation.FinalResult(result with { ResultVersion = 1 }, request, privateTiming: verify ||
            (result.OfficialTiming?.Any(t => t.PlayerId == 1) == true && request.Options.Mode == "public-duel"));
        if (result.Recording.DurableThroughSeq > checkpoint ||
            (verify || verifyScore) && result.Recording.DurableThroughSeq != checkpoint)
            throw Invalid("Result journal has not been fully ingested.");
        if (verifyScore || verify)
        {
            if (result.Outcome != "finished" || result.Scores.Any(score => score.Score != scores.GetValueOrDefault(score.PlayerId)))
                throw Invalid("Engine score and completed turns do not agree.");
        }
        if (!verify) return;
        if (result.Recording.Status != "complete" || result.Outcome != "finished")
            throw Invalid("Only a completed recording of a finished execution can be verified.");
        if (result.OfficialTiming is null) throw Invalid("Official timing is unavailable for verification.");
        foreach (var timing in result.OfficialTiming)
        {
            totals.TryGetValue(timing.PlayerId, out var count);
            if (count != (timing.Invoked, timing.Measured, timing.Unknown, timing.MeasuredNs))
                throw Invalid("Engine timing and stored calls do not agree.");
        }
    }

    public static InvalidDataException Invalid(string message) => new(message);
}
