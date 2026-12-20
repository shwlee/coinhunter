using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Execution.Host.Services;
using CoinHunter.Infrastructure.Storage;

internal static class OfficialTimingChecks
{
    public static async Task Run(string root)
    {
        int checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
            checks++;
        }
        void Reject(FinalExecutionResult value, ExecutionRequest request)
        {
            try { ContractValidation.FinalResult(value, request); }
            catch (InvalidDataException) { checks++; return; }
            throw new Exception("Invalid final timing was accepted.");
        }

        var example = JsonSerializer.Deserialize<EngineEnvelope>(
            await File.ReadAllTextAsync(Path.Combine(root, "contracts/initialize.example.json")), Protocol.JsonOptions)!;
        var request = example.Payload.Deserialize<ExecutionRequest>(Protocol.JsonOptions)! with { MatchId = Guid.NewGuid() };
        var player = request.Participants.Single();
        var timing = new ParticipantOfficialTiming(player.PlayerId, player.RunId, 1, 1, 0, 123, 123);
        var valid = new FinalExecutionResult
        {
            ContractVersion = 1, MatchId = request.MatchId, ResultVersion = 1, Outcome = "finished",
            Reason = "coins-collected", Scores = [new(player.PlayerId, 10)], OfficialTiming = [timing],
            Recording = new() { Status = "complete", DurableThroughSeq = 2 }
        };
        ContractValidation.FinalResult(valid, request);
        foreach (var invalid in new[]
        {
            timing with { RunId = Guid.NewGuid() },
            timing with { PlayerId = 3 },
            timing with { Unknown = 1 },
            timing with { TotalNs = 0 },
            timing with { Measured = 2 },
            timing with { MeasuredNs = OfficialCallTiming.MaxSafeInteger + 1 },
            timing with { Invoked = 0, Measured = 0 }
        })
            Reject(valid with { OfficialTiming = [invalid] }, request);
        Reject(valid with { OfficialTiming = [timing, timing] }, request);
        Reject(valid with { OfficialTiming = [] }, request);
        Reject(valid with { Scores = [] }, request);
        ContractValidation.FinalResult(valid with { OfficialTiming = null }, request); // old receipt

        var directory = Path.Combine(root, "artifacts", "official-timing-" + Guid.NewGuid().ToString("N"));
        var journals = Path.Combine(directory, "journals");
        Directory.CreateDirectory(journals);
        var partial = Path.Combine(journals, request.MatchId + ".partial.jsonl");
        var pending = timing with { Unknown = 1, TotalNs = null };
        var terminal = new JsonObject
        {
            ["seq"] = 1, ["type"] = "finished",
            ["payload"] = new JsonObject
            {
                ["reason"] = "coins-collected",
                ["game"] = new JsonObject { ["status"] = "finished", ["reason"] = "coins-collected",
                    ["players"] = new JsonArray(new JsonObject { ["id"] = player.PlayerId, ["score"] = 10 }) },
                ["officialTiming"] = JsonSerializer.SerializeToNode(new[] { pending }, Protocol.JsonOptions)
            }
        };
        var late = new JsonObject
        {
            ["seq"] = 2, ["type"] = "late-result",
            ["payload"] = new JsonObject { ["officialTiming"] = JsonSerializer.SerializeToNode(new[] { timing }, Protocol.JsonOptions) }
        };
        await File.WriteAllTextAsync(partial, terminal.ToJsonString(Protocol.JsonOptions) + "\n{\"seq\":");
        var record = new ExecutionRecord { Request = request, Fingerprint = "test" };
        var recovery = await JournalRecovery.Scan(directory, request.MatchId);
        Check(ExecutionManager.RecoverFinished(record, recovery), "Lost engine receipt lost completed score.");
        Check(record.Result?["scores"]?[0]?.Int("score") == 10 && record.Result.Text("outcome") == "finished" &&
            record.Result["officialTiming"]?[0]?.Int("unknown") == 1 &&
            record.Result["officialTiming"]?[0]?["totalNs"] is null,
            "Incomplete call was identified as a valid time or score was lost.");
        await File.AppendAllTextAsync(partial, late.ToJsonString(Protocol.JsonOptions) + "\n");
        recovery = await JournalRecovery.Scan(directory, request.MatchId);
        Check(ExecutionManager.RecoverFinished(record, recovery) &&
            record.Result?["officialTiming"]?[0]?["totalNs"]?.GetValue<long>() == 123 &&
            record.Result["recording"]?.Text("receiptStatus") == "recovered-score",
            "Durable late observation was not preserved.");
        Console.WriteLine($"Official timing checks: {checks} passed.");
    }
}
