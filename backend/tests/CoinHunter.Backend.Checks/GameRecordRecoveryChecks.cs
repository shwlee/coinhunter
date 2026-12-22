using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Execution.Host.Services;
using CoinHunter.Infrastructure.Resources;
using CoinHunter.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

internal static class GameRecordRecoveryChecks
{
    public static async Task Run(string root, string directory, IGameRecordStore store, ExecutionRequest template,
        Action<bool, string> check)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Backend:Root"] = root, ["Backend:ExecutionRoot"] = Path.Combine(directory, "recovery-execution"),
            ["Backend:DataRoot"] = Path.Combine(directory, "recovery-operations"),
            ["Backend:ExchangeRoot"] = Path.Combine(directory, "recovery-exchange")
        }).Build();
        var settings = new StorageSettings(config);
        var content = new GameContent(settings);
        var limits = new ExecutionResourceSettings(config);
        string Game(Guid id) => Path.Combine(settings.ExecutionRoot, "games", id.ToString());
        string Journal(Guid id) => Path.Combine(settings.ExecutionRoot, GameRecordIngestion.JournalDirectory, id + ".jsonl");
        ExecutionRequest Request() => template with
        {
            MatchId = Guid.NewGuid(), RequestId = Guid.NewGuid(),
            Participants = [template.Participants[0] with { RunId = Guid.NewGuid() }]
        };
        async Task Until(Func<Task<bool>> condition)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            while (!await condition()) await Task.Delay(50, timeout.Token);
        }
        static JsonObject Json(object value) => JsonSerializer.SerializeToNode(value, Protocol.JsonOptions)!.AsObject();
        async Task<(FinalExecutionResult Result, byte[][] Lines)> Fixture(ExecutionRequest request, bool duplicate = false)
        {
            var player = request.Participants[0];
            var timings = request.Participants.Select(p => p.PlayerId == 0
                ? new ParticipantOfficialTiming(0, p.RunId, 1, 1, 0, 1000, 1000)
                : new ParticipantOfficialTiming(p.PlayerId, p.RunId, 0, 0, 0, 0, 0)).ToArray();
            var game = new { status = "finished", reason = "coins-collected",
                players = request.Participants.Select(p => new { id = p.PlayerId, score = p.PlayerId == 0 ? 10 : 0, position = 5 }).ToArray() };
            var action = new { type = "move", from = 4, to = 5, startedAt = 2.0 };
            var runtime = new { name = "quickjs", version = "test" };
            var lines = new List<byte[]>();
            void Add(string type, object payload) => lines.Add(JsonSerializer.SerializeToUtf8Bytes(new
            {
                schemaVersion = 1, seq = lines.Count + 1, timeMs = (double)lines.Count, utc = DateTimeOffset.UtcNow, type, payload
            }, Protocol.JsonOptions));
            Add("execution-created", new { matchId = request.MatchId, requestId = request.RequestId, participants = request.Participants, map = request.Map });
            Add("prepared", new
            {
                players = request.Participants.Select(p => new { id = p.PlayerId, role = p.PlayerId == 0 ? "current" : "opponent" }),
                runners = request.Participants.Select(p => new { playerId = p.PlayerId, gameId = request.MatchId, runId = p.RunId, language = p.Language, runtime, adapterVersion = "test" }),
                artifacts = request.Participants.Select(p => new { playerId = p.PlayerId, artifact = new { artifactId = Guid.NewGuid(), language = p.Language, source = p.Source, runtime, adapterVersion = "test" } })
            });
            Add("started", new { });
            Add("turn-requested", new { player = 0, turn = 1, position = 4, jump = false });
            void Call(long ns)
            {
                Add("algorithm-dispatched", new { player = 0, turn = 1, callId = 1L });
                Add("algorithm-result", new { player = 0, turn = 1, result = new
                {
                    gameId = request.MatchId, playerId = 0, runId = player.RunId, callId = 1L, instanceId = Guid.NewGuid(),
                    status = "ok", timings = new { executionMs = ns / 1_000_000.0, officialCall = new OfficialCallTiming(true, ns, 1_000_000_000) }
                } });
            }
            if (duplicate) Call(1_001_000);
            Call(1000);
            Add("action-started", new { player = 0, turn = 1, action });
            Add("action-completed", new { player = 0, turn = 1, action, game });
            Add("finished", new { reason = "coins-collected", game, officialTiming = timings });
            var result = new FinalExecutionResult
            {
                ContractVersion = 1, MatchId = request.MatchId, ResultVersion = 1, Outcome = "finished", Reason = "coins-collected",
                Scores = game.players.Select(p => new ParticipantScore(p.id, p.score)).ToArray(), OfficialTiming = timings,
                Snapshot = JsonSerializer.SerializeToElement(new { sequence = 1, game, logs = Array.Empty<object>() }, Protocol.JsonOptions),
                Recording = new() { Status = "complete", Key = request.MatchId.ToString(), DurableThroughSeq = lines.Count }
            };
            Directory.CreateDirectory(Game(request.MatchId));
            Directory.CreateDirectory(Path.GetDirectoryName(Journal(request.MatchId))!);
            await AtomicFile.Json(Path.Combine(Game(request.MatchId), "request.json"), Json(request));
            await AtomicFile.Json(Path.Combine(Game(request.MatchId), GameRecordIngestion.Marker), new JsonObject { ["version"] = 1 });
            await File.WriteAllTextAsync(Journal(request.MatchId), string.Join('\n', lines.Select(Encoding.UTF8.GetString)) + "\n");
            await AtomicFile.Json(Path.Combine(settings.ExecutionRoot, GameRecordIngestion.JournalDirectory, request.MatchId + ".result.json"),
                Json(new { contractVersion = 1, matchId = request.MatchId, payload = result }));
            return (result, lines.ToArray());
        }

        var missingPublic = Request();
        await Fixture(missingPublic);
        var duel = Request();
        duel = duel with { Scope = duel.Scope with { Kind = "user" },
            Options = duel.Options with { Mode = "public-duel", OpponentName = "opponent" },
            Participants = [duel.Participants[0], duel.Participants[0] with { PlayerId = 1, RunId = Guid.NewGuid(), StartSlot = 1, CharacterId = "kobi" }] };
        await Fixture(duel);
        var scoreOnly = Request();
        await Fixture(scoreOnly);
        File.Delete(Path.Combine(Path.GetDirectoryName(Journal(scoreOnly.MatchId))!, scoreOnly.MatchId + ".result.json"));
        var corruptPublic = Request();
        await Fixture(corruptPublic);
        await File.WriteAllTextAsync(Path.Combine(Game(corruptPublic.MatchId), "status.json"), "{truncated");
        var duplicate = Request();
        var conflicting = await Fixture(duplicate, duplicate: true);
        // Recreate a v2 database row admitted by the old same-batch projection.
        await store.RegisterAsync(new(duplicate, DateTimeOffset.UtcNow));
        var legacyProjection = new GameJournalProjection(duplicate);
        foreach (var line in conflicting.Lines) legacyProjection.Add(line);
        await store.ApplyAsync(duplicate.MatchId, legacyProjection.TakeBatch());
        await store.StoreResultAsync(conflicting.Result, true);

        var repaired = Request();
        var repairedFixture = await Fixture(repaired);
        await store.RegisterAsync(new(repaired, DateTimeOffset.UtcNow));
        var oldProjection = new GameJournalProjection(repaired, privateStream: true);
        foreach (var line in repairedFixture.Lines) oldProjection.Add(line);
        await store.ApplyAsync(repaired.MatchId, oldProjection.TakeBatch());
        await store.StoreResultAsync(repairedFixture.Result with
        {
            Outcome = "failed", Reason = "execution-host-restarted", Scores = [], OfficialTiming = null
        }, false);

        var brokenId = Guid.NewGuid();
        Directory.CreateDirectory(Game(brokenId));
        await File.WriteAllTextAsync(Path.Combine(Game(brokenId), "request.json"), "{truncated");
        Guid? notification;
        using (var ingestion = new GameRecordIngestion(settings, store, NullLogger<GameRecordIngestion>.Instance))
        using (var manager = new ExecutionManager(settings, content, new ExecutionResources(limits), limits, ingestion: ingestion))
        {
            await manager.StartAsync(default);
            await ingestion.StartAsync(default);
            try
            {
                await Until(async () => (await store.GetAsync(missingPublic.MatchId))?.Result?.Verification == "verified" &&
                    (await store.GetAsync(corruptPublic.MatchId))?.Result?.Verification == "verified" &&
                    (await store.GetAsync(duel.MatchId))?.Result?.Verification == "verified" &&
                    (await store.GetAsync(scoreOnly.MatchId))?.Result?.Result.Outcome == "finished" &&
                    (await store.GetAsync(duplicate.MatchId))?.Ingestion?.Status == "recording-error" &&
                    (await store.GetAsync(repaired.MatchId))?.Result?.Result.ResultVersion == 2);
                var recovered = (await store.GetAsync(missingPublic.MatchId))!;
                notification = recovered.Result!.NotificationId;
                check(recovered.Result.Result.Scores.Single().Score == 10 && notification.HasValue &&
                    manager.Get(missingPublic.MatchId).Result?.Text("outcome") == "finished",
                    "Private receipt did not recover independently of public files.");
                check(manager.Get(corruptPublic.MatchId).Result?.Text("outcome") == "finished" &&
                    File.Exists(Path.Combine(Game(brokenId), GameRecordIngestion.StateFile)), "Per-game corruption blocked or lost recovery.");
                check(manager.Get(duel.MatchId).Result?["officialTiming"]?.AsArray().Count == 1 &&
                    (await store.GetAsync(duel.MatchId))?.Result?.Result.OfficialTiming?.Length == 2,
                    "Recovery exposed an opponent's private timing.");
                check((await store.GetAsync(scoreOnly.MatchId))?.Result is { Verification: "imported", NotificationId: null, Ingestion.ScoreVerified: true } score &&
                    score.Result.Scores.Single().Score == 10, "A durable final score without receipt was discarded or certified.");
                try { manager.Get(brokenId); throw new Exception("Corrupt execution ID was not quarantined."); }
                catch (ServiceFault error) when (error.Status == 503) { }
                var corrupt = (await store.GetAsync(duplicate.MatchId))!;
                check(corrupt.Result is { Verification: "unverified", NotificationId: null } && corrupt.Ingestion?.ErrorCode == "journal-integrity" &&
                    !(await store.PendingNotificationsAsync()).Any(n => n.ExecutionId == duplicate.MatchId),
                    "Conflicting duplicate was certified or its failure was not durable.");
                check((await store.ResultAsync(repaired.MatchId, 1))?.Result.Outcome == "failed" &&
                    (await store.ResultAsync(repaired.MatchId, 2)) is { Verification: "verified", NotificationId: not null },
                    "A recovered old failure did not preserve the old result and publish a corrected version.");

                // Exercise the real engine with an unwritable status.json target.
                var source = await new FileSourceStore(settings.ExchangeRoot).Put(new MemoryStream(Encoding.UTF8.GetBytes(
                    "module.exports=class{initialize(n,c){this.c=c;}getName(){return 'recovery';}moveNext(m,p){let t=m.findIndex(v=>v>0);if(t<0)return -1;let x=p%this.c,tx=t%this.c;return x<tx?2:x>tx?0:p<t?3:1;}}")));
                var live = Request();
                var defaults = content.Defaults;
                defaults["actionMs"] = 50; defaults["runningTimeMs"] = 10000; defaults["itemFirstMs"] = 10000;
                live = live with
                {
                    Map = live.Map with { Tiles = [0,0,0,0,0,10,10,0,0,10,10,0,0,0,0,0],
                        Settings = JsonSerializer.SerializeToElement(defaults, Protocol.JsonOptions) },
                    Participants = [live.Participants[0] with { Source = source }]
                };
                var record = await manager.Accept(live, default);
                string status = Path.Combine(Game(live.MatchId), "status.json");
                Directory.CreateDirectory(status);
                try
                {
                    await manager.Start(record);
                    await record.Closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    await Until(async () => (await store.GetAsync(live.MatchId))?.Result?.Verification == "verified");
                    check(Directory.Exists(status), "The blocked public status path did not exercise finalization failure.");
                }
                finally { Directory.Delete(status); }
                await Until(() => Task.FromResult(File.Exists(status)));
                check(record.Result?.Text("outcome") == "finished", "Public persistence failure prevented game finalization.");
            }
            finally { await manager.StopAsync(default); await ingestion.StopAsync(default); }
        }

        // A committed score-only result must survive a later damaged request
        // file, even though there is no complete timing receipt or seal.
        await File.WriteAllTextAsync(Path.Combine(Game(scoreOnly.MatchId), "request.json"), "{truncated");
        var counted = new GameRecordStoreChecks.FaultingGameRecordStore(store);
        using (var ingestion = new GameRecordIngestion(settings, counted, NullLogger<GameRecordIngestion>.Instance))
        using (var manager = new ExecutionManager(settings, content, new ExecutionResources(limits), limits, ingestion: ingestion))
        {
            await manager.StartAsync(default);
            await ingestion.StartAsync(default);
            try
            {
                await Until(() => Task.FromResult(ingestion.Status(missingPublic.MatchId) == "complete" &&
                    ingestion.Status(repaired.MatchId) == "complete"));
                check(!counted.ApplyAttempts.ContainsKey(missingPublic.MatchId) && !counted.ApplyAttempts.ContainsKey(repaired.MatchId) &&
                    (await store.GetAsync(missingPublic.MatchId))?.Result?.NotificationId == notification,
                    "A sealed completed result was replayed or produced a new notification after restart.");
                var score = (await store.GetAsync(scoreOnly.MatchId))!;
                var visible = ingestion.VisibleResult(scoreOnly.MatchId, score.Result);
                check(score.Ingestion is { Status: "recording-unverified", ScoreVerified: true } &&
                    visible?.Ingestion is { Status: "recording-unverified", ScoreVerified: true, ErrorCode: "request-recovery-failed" } &&
                    visible.Result.Outcome == "finished" && visible.Result.Scores.Single().Score == 10,
                    "A request quarantine erased a committed score-only proof.");
            }
            finally { await manager.StopAsync(default); await ingestion.StopAsync(default); }
        }
    }
}
