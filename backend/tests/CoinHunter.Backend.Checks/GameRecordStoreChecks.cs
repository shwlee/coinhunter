using System.Text.Json;
using CoinHunter.Contracts;
using CoinHunter.Execution.Host.Services;
using CoinHunter.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;

internal static class GameRecordStoreChecks
{
    public static async Task Run(string root, string mode)
    {
        var example = JsonSerializer.Deserialize<EngineEnvelope>(await File.ReadAllTextAsync(
            Path.Combine(root, "contracts/initialize.example.json")), Protocol.JsonOptions)!;
        var origin = example.Payload.Deserialize<ExecutionRequest>(Protocol.JsonOptions)!;
        var player = origin.Participants[0] with { RunId = Guid.NewGuid() };
        var request = origin with { MatchId = Guid.NewGuid(), RequestId = Guid.NewGuid(), Participants = [player] };
        var registration = new GameRegistration(request, DateTimeOffset.UtcNow);
        string directory = Path.Combine(root, "artifacts", "game-store-checks-" + Guid.NewGuid().ToString("N"));
        string? connection = mode == "postgresql"
            ? Environment.GetEnvironmentVariable("COINHUNTER_GAME_TEST_CONNECTION") ?? throw new ArgumentException("Game test connection required.")
            : null;
        IGameRecordStore Create() => connection is null ? new FileGameRecordStore(directory) : new PostgreSqlGameRecordStore(connection);
        int checks = 0;
        void Check(bool condition, string message) { if (!condition) throw new Exception(message); checks++; }
        async Task Reject(Func<Task> operation)
        {
            try { await operation(); }
            catch (InvalidDataException) { checks++; return; }
            throw new Exception("Conflicting game data was accepted.");
        }
        if (connection is not null)
        {
            Check((await GamePostgreSqlMigrations.Status(connection)).CurrentVersion == 0, "Game test database must be empty.");
            Check((await GamePostgreSqlMigrations.Apply(connection)).IsCurrent &&
                (await GamePostgreSqlMigrations.Apply(connection)).IsCurrent, "Game migration is not idempotent.");
        }
        var id = request.MatchId;
        var run = player.RunId;
        GameJournalEntry Entry(long seq) => new(seq, new string("0123456789abcdef"[(int)seq % 16], 64), "test");
        var batch1 = new GameRecordBatch([Entry(1), Entry(2)], [new(player, "current")],
            [new(0, 1, 2, false, 0, "requested", 1)], [new(0, run, 1, 1, 2, 2, "dispatched")], new("running", 0));
        var batch2 = new GameRecordBatch(Enumerable.Range(3, 8).Select(i => Entry(i)).ToArray(), [],
            [new(0, 1, 4, false, 0, "completed", 1, "move", 1, 10, 10, 1, 2),
             new(0, 2, 6, true, 1, "completed", null, "jump", 5, 10, 0, 3, 4),
             new(0, 3, 10, false, 5, "completed", 2, "penalty", 5, 10, 0, 5, 6)],
            [new(0, run, 1, 1, 3, 2, "ok", Guid.NewGuid(), true, 0, 1_000_000_000, 1, 3),
             new(0, run, 2, 3, 9, 8, "exception", Guid.NewGuid(), true, null, 1_000_000_000, 1, 9)], new("finished", 0, 6));
        var result = new FinalExecutionResult
        {
            ContractVersion = 1, MatchId = id, ResultVersion = 1, Outcome = "finished", Reason = "coins-collected",
            Recording = new() { Status = "complete", Key = id.ToString(), DurableThroughSeq = 10 },
            Scores = [new(0, 10)], OfficialTiming = [new(0, run, 2, 1, 0, 0, null)]
        };
        Guid? notification;
        await using (var store = Create())
        {
            await store.VerifyAsync();
            await store.RegisterAsync(registration);
            await store.RegisterAsync(registration);
            await Reject(() => store.RegisterAsync(registration with { Request = request with { Map = request.Map with { Revision = 2 } } }));
            await Reject(() => store.RegisterAsync(registration with { Request = request with { MatchId = Guid.NewGuid() } }));
            await store.ApplyAsync(id, batch1);
            await store.ApplyAsync(id, batch1);
            await Reject(() => store.ApplyAsync(id, batch1 with { Entries = [batch1.Entries[0] with { Digest = new string('f', 64) }, batch1.Entries[1]] }));
            await Reject(() => store.ApplyAsync(id, batch2 with { Entries = batch2.Entries.Skip(1).ToArray() }));
            Check((await store.GetAsync(id))?.Checkpoint == 2, "Failed batch changed checkpoint.");
            await store.ApplyAsync(id, batch2);
            var calls = await store.CallsAsync(id, 0);
            Check(calls.Length == 2 && calls[0].ElapsedNs == 0 && calls[1].Invoked == true && calls[1].ElapsedNs is null, "Zero or missing timing was lost.");
            Check((await store.TurnsAsync(id, 0, 1, 1)).Single() is { Jump: true, CallId: null }, "Jump incorrectly has a call.");
            await Reject(() => store.StoreResultAsync(result with { OfficialTiming = [result.OfficialTiming![0] with { MeasuredNs = 1 }] }, true));
            await Reject(() => store.StoreResultAsync(result with { Scores = [new(0, 11)] }, true));
            var imported = await store.StoreResultAsync(result, false);
            Check(imported is { Verification: "imported", NotificationId: null }, "Imported receipt was presented as verified.");
            var final = await store.StoreResultAsync(result, true);
            notification = final.NotificationId;
            Check(final.Verification == "verified" && notification is not null &&
                (await store.StoreResultAsync(result, true)).NotificationId == notification, "Duplicate result generated another notice.");
            await Reject(() => store.StoreResultAsync(result with { Scores = [new(0, 20)] }, true));
            await store.ApplyAsync(id, batch2); // a verified result still allows exact journal replay
        }
        await using (var store = Create())
        {
            var header = await store.GetAsync(id);
            Check(header?.Checkpoint == 10 && header.Result?.NotificationId == notification &&
                header.Progress.State == "finished", "Game records did not survive store reopen.");
            Check((await store.ResultAsync(id, 1))?.Result.Scores.Single().Score == 10 &&
                await store.ResultAsync(id, 2) is null, "Immutable result version lookup failed.");
            Check((await store.CallsAsync(id, 0, 1, 1)).Single().CallId == 2, "Call pagination failed.");

            var failedRequest = request with { MatchId = Guid.NewGuid(), RequestId = Guid.NewGuid() };
            await store.RegisterAsync(new(failedRequest, DateTimeOffset.UtcNow));
            var projection = new GameJournalProjection(failedRequest);
            projection.Add(JsonSerializer.SerializeToUtf8Bytes(new
            {
                seq = 1, type = "execution-created", timeMs = 0,
                payload = new { matchId = failedRequest.MatchId, requestId = failedRequest.RequestId,
                    randomSeed = "seed", environment = new GameExecutionEnvironment("test", "test-os", "test-arch", 4, 1024, null) }
            }, Protocol.JsonOptions));
            projection.Add(JsonSerializer.SerializeToUtf8Bytes(new
            {
                seq = 2, type = "turn-requested", timeMs = 1, payload = new { player = 0, turn = 1, position = 0, jump = false }
            }, Protocol.JsonOptions));
            projection.Add(JsonSerializer.SerializeToUtf8Bytes(new
            {
                seq = 3, type = "runtime-failure", timeMs = 2,
                payload = new { player = 0, turn = 1, callId = 1, runId = run, code = "unavailable" }
            }, Protocol.JsonOptions));
            await store.ApplyAsync(failedRequest.MatchId, projection.TakeBatch());
            var failed = (await store.CallsAsync(failedRequest.MatchId, 0)).Single();
            Check(failed.CallId == 1 && failed.DispatchSequence is null && failed.SettlementSequence == 3 &&
                failed.Invoked is null, "A failure preceding dispatch invented a timing observation.");
            var metadata = await store.GetAsync(failedRequest.MatchId);
            Check(metadata?.Progress.RandomSeed == "seed" && metadata.Progress.Environment?.EngineVersion == "test",
                "Execution environment or random seed was lost.");

            if (Environment.GetEnvironmentVariable("COINHUNTER_GAME_IMPORT_ROOT") is { Length: > 0 } importRoot)
            {
                var settings = new StorageSettings(new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Backend:Root"] = root,
                        ["Backend:DataRoot"] = Path.Combine(directory, "operations"),
                        ["Backend:ExchangeRoot"] = Path.Combine(directory, "exchange"),
                        ["Backend:ExecutionRoot"] = importRoot
                    }).Build());
                var report = await GameJournalImport.Run(settings, store);
                int verified = 0;
                foreach (var game in Directory.EnumerateDirectories(Path.Combine(importRoot, "games")))
                {
                    if (!Guid.TryParse(Path.GetFileName(game), out var importedId)) continue;
                    var imported = (await store.GetAsync(importedId))?.Result;
                    if (imported?.Result is not { Outcome: "finished", OfficialTiming: { } timing, Recording.Status: "complete" } completed ||
                        timing.Any(t => t.TotalNs is null)) continue;
                    var verifiedResult = await store.StoreResultAsync(completed, true);
                    Check(verifiedResult.Verification == "verified" && verifiedResult.NotificationId is not null,
                        "Real mixed game aggregate did not verify.");
                    verified++;
                }
                Check(verified > 0, "Real completed mixed-language game was not verified.");
                Console.WriteLine($"Imported {report.Executions} fixture executions, verified {verified} complete mixed games.");
            }
        }
        Console.WriteLine($"Game record store {mode}: {checks} checks passed.");
    }
}
