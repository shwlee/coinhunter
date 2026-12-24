using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Net;
using System.Net.Sockets;
using CoinHunter.Contracts;
using CoinHunter.Execution.Host.Controllers;
using CoinHunter.Execution.Host.Services;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Execution;
using CoinHunter.Infrastructure.Resources;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Operations.Api.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

internal static class TournamentChecks
{
    public static async Task Run(string root, string mode)
    {
        int checks = 0;
        void Check(bool condition, string message)
        { if (!condition) throw new Exception(message); checks++; }
        async Task Reject(Func<Task> action)
        {
            try { await action(); }
            catch (ServiceFault) { checks++; return; }
            throw new Exception("Invalid tournament operation was accepted.");
        }
        var directory = Path.Combine(root, "artifacts", "tournament-checks-" + Guid.NewGuid().ToString("N"));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Backend:Root"] = root, ["Backend:DataRoot"] = Path.Combine(directory, "operations"),
            ["Backend:ExchangeRoot"] = Path.Combine(directory, "exchange"), ["Backend:ExecutionRoot"] = Path.Combine(directory, "execution"),
            ["Backend:CSharpValidation:Enabled"] = "true",
            ["Backend:CSharpValidation:HostAssembly"] = Path.Combine(root, "src/CoinHunter.CSharp.Host/bin/Debug/net10.0/CoinHunter.CSharp.Host.dll"),
            ["Backend:Languages:CSharpBetaEnabled"] = "true", ["Backend:Languages:CSharpPolicyEnabled"] = "true"
        }).Build();
        var settings = new StorageSettings(config);
        var content = new GameContent(settings);
        var limits = new ExecutionResourceSettings(config);
        var resources = new ExecutionResources(limits);
        var operationsConnection = mode == "postgresql" ? Environment.GetEnvironmentVariable("COINHUNTER_TEST_POSTGRESQL") ??
            throw new ArgumentException("Operations test DB required.") : null;
        var gamesConnection = mode == "postgresql" ? Environment.GetEnvironmentVariable("COINHUNTER_GAME_TEST_CONNECTION") ??
            throw new ArgumentException("Game test DB required.") : null;
        if (operationsConnection is not null) await PostgreSqlAccountStore.Migrate(operationsConnection);
        if (gamesConnection is not null) await GamePostgreSqlMigrations.Apply(gamesConnection);
        using var accountDb = operationsConnection is null ? null : new PostgreSqlAccountStore(settings, operationsConnection);
        using var fileDb = operationsConnection is null ? new FileTournamentStore(Path.Combine(settings.DataRoot, "tournaments")) : null;
        ITournamentStore store = accountDb is null ? fileDb! : new PostgreSqlTournamentStore(accountDb);
        var uncertain = new UncertainTournamentStore(store);
        await using IGameRecordStore games = gamesConnection is null ? new FileGameRecordStore(Path.Combine(directory, "game-db")) : new PostgreSqlGameRecordStore(gamesConnection);
        using var ingestion = new GameRecordIngestion(settings, games, NullLogger<GameRecordIngestion>.Instance);
        var hosts = new CSharpHostManager(resources);
        await hosts.StartAsync(default);
        await using var csharp = new CSharpValidationService(settings, content, resources, hosts, config);
        using var engine = new ExecutionManager(settings, content, resources, limits, csharp, config, ingestion);
        await engine.StartAsync(default); await ingestion.StartAsync(default); await csharp.StartAsync(default);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}");
        listener.Stop();
        var backendSettings = new BackendSettings
        {
            Service = Protocol.ExecutionService, ListenUrl = url, PublicUrl = url, ExecutionUrl = url,
            InternalServiceKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), TrustedProxies = []
        };
        var web = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(InternalController).Assembly.GetName().Name, EnvironmentName = "Development", ContentRootPath = root
        });
        web.AddBackendFoundation(backendSettings);
        web.Services.AddControllers().AddApplicationPart(typeof(InternalController).Assembly);
        web.Services.AddSingleton(engine); web.Services.AddSingleton(ingestion); web.Services.AddSingleton(csharp);
        web.Services.AddSingleton<GameReplayReader>();
        web.Services.AddSingleton(settings); web.Services.AddSingleton<IGameRecordStore>(games);
        web.Services.AddSingleton(new AlgorithmLanguages(config));
        web.Services.AddHttpClient("execution", client => client.Timeout = TimeSpan.FromSeconds(40));
        await using var app = web.Build();
        app.UseBackendFoundation(backendSettings);
        await app.StartAsync();
        using var unauthorizedClient = new HttpClient();
        using var denied = await unauthorizedClient.GetAsync(new Uri(url, "/internal/v1/game-records/notifications?tournamentOnly=true"));
        Check(denied.StatusCode == HttpStatusCode.Unauthorized, "The private game result API accepted an unauthenticated request.");
        var executionClient = new ExecutionClient(app.Services.GetRequiredService<IHttpClientFactory>(), backendSettings);
        var gateway = new TestGateway(new TournamentExecutionGateway(executionClient));
        var sources = new FileSourceStore(Path.Combine(settings.DataRoot, "test-originals"), preserveLanguageExtension: true);
        using var coordinator = new TournamentCoordinator(uncertain, gateway, settings, sources, content, config, NullLogger<TournamentCoordinator>.Instance);
        var now = DateTimeOffset.UtcNow;
        async Task<SourceReference> Code(string code, string language = "javascript") =>
            await sources.Put(new MemoryStream(Encoding.UTF8.GetBytes(code)), language: language);
        async Task<TournamentState> Read(Guid id) => (await store.GetAsync(id))!;
        async Task Until(Func<Task<bool>> done, int seconds = 45)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            while (!await done())
            {
                await coordinator.Reconcile(deadline.Token);
                await Task.Delay(100, deadline.Token);
            }
        }
        try
        {
            var js = await Code("module.exports=class{initialize(n,c){this.c=c;}getName(){return 'collector';}moveNext(m,p){let t=m.findIndex(v=>v>0);if(t<0)return -1;let x=p%this.c,tx=t%this.c;return x<tx?2:x>tx?0:p<t?3:1;}}");
            var idle = await Code("module.exports=class{initialize(){}getName(){return 'bot';}moveNext(){return -1;}}");
            var cs = await Code("public class Player{public void Initialize(int n,int c,int r){} public string GetName(){return \"csharp\";} public int MoveNext(int[] map,int p,int[] items){return -1;}}", "csharp");
            var entries = Enumerable.Range(0, 8).Select(i => new TournamentEntry(Guid.NewGuid(), Guid.NewGuid(), "Entry " + i)).ToArray();
            var submissions = new List<TournamentSubmission>();
            for (int i = 0; i < entries.Length; i++)
            {
                var id = Guid.NewGuid();
                string language = i == 1 ? "csharp" : "javascript";
                var pinned = await coordinator.FreezeSource(id, i == 1 ? cs : i % 2 == 0 ? js : idle, language);
                submissions.Add(new(id, entries[i].Id, Guid.NewGuid().ToString(), 1, "Frozen " + i, language, pinned, now.AddMinutes(-5), i + 1));
            }
            var bots = new List<TournamentBot>();
            for (int i = 0; i < 3; i++)
            {
                var id = Guid.NewGuid();
                bots.Add(new(id, "Bot " + i, "javascript", await coordinator.FreezeSource(id, idle, "javascript")));
            }
            var round = new TournamentRound(Guid.NewGuid(), "round16", 1);
            var final = new TournamentRound(Guid.NewGuid(), "final", 2);
            var first = new TournamentGroup(Guid.NewGuid(), round.Id, 1, 1);
            var second = new TournamentGroup(Guid.NewGuid(), round.Id, 2, 1);
            var championship = new TournamentGroup(Guid.NewGuid(), final.Id, 1, 0);
            TournamentSlot[] GroupSlots(TournamentGroup group, int entry) =>
                [new(Guid.NewGuid(), group.Id, 0, "pengko", EntryId: entries[entry].Id),
                 new(Guid.NewGuid(), group.Id, 1, "dino", EntryId: entries[entry + 1].Id),
                 new(Guid.NewGuid(), group.Id, 2, "kobi", BotId: bots[0].Id),
                 new(Guid.NewGuid(), group.Id, 3, "kobi", BotId: bots[1].Id)];
            var firstSlots = GroupSlots(first, 0);
            var secondSlots = GroupSlots(second, 2);
            TournamentSlot[] finalSlots = [new(Guid.NewGuid(), championship.Id, 0, "pengko", FromGroupId: first.Id, FromRank: 1),
                new(Guid.NewGuid(), championship.Id, 3, "dino", FromGroupId: second.Id, FromRank: 1)];
            var defaults = content.Defaults; defaults["actionMs"] = 100; defaults["runningTimeMs"] = 10000; defaults["itemFirstMs"] = 10000;
            var cells = new int[36]; foreach (int index in new[] { 14, 15, 20, 21 }) cells[index] = 10;
            var mapSnapshot = new MapSnapshot { Id = "private-event-map", Revision = 1, Columns = 6, Rows = 6,
                Tiles = cells, Settings = JsonSerializer.SerializeToElement(defaults, Protocol.JsonOptions) };
            var assignment = new TournamentMap(Guid.NewGuid(), round.Id, "regular", 1, mapSnapshot, false, false, 1234);
            var fixtureA = new TournamentFixture(Guid.NewGuid(), first.Id, assignment.Id, "regular", 1, firstSlots.Select(s => s.Id).ToArray());
            var fixtureB = new TournamentFixture(Guid.NewGuid(), second.Id, assignment.Id, "regular", 1, secondSlots.Select(s => s.Id).ToArray());
            var plan = new TournamentPlan(Guid.NewGuid(), Guid.NewGuid(), "Tournament storage checks", now.AddMinutes(-2), now.AddMinutes(-1),
                entries, submissions.ToArray(), bots.ToArray(), [round, final], [first, second, championship],
                [.. firstSlots, .. secondSlots, .. finalSlots], [assignment], [fixtureA, fixtureB]);
            await coordinator.Create(plan);
            await coordinator.Create(plan);
            var longSettings = content.Defaults;
            longSettings["actionMs"] = 10000;
            longSettings["runningTimeMs"] = 180000;
            longSettings["itemFirstMs"] = 180000;
            var trialPlan = plan with { Id = Guid.NewGuid(), Name = "Priority trial", Maps = [
                assignment with { Map = mapSnapshot with { Settings = JsonSerializer.SerializeToElement(longSettings, Protocol.JsonOptions) } }] };
            await coordinator.Create(trialPlan);
            var priorityTrial = await coordinator.Queue(trialPlan.Id, fixtureB.Id, Guid.NewGuid(), "test");
            await Until(async () => TournamentTransitions.Attempt(await Read(trialPlan.Id), priorityTrial.ExecutionId).State == "running");
            var key = Guid.NewGuid();
            var a = await coordinator.Queue(plan.Id, fixtureA.Id, key, "official");
            Check((await coordinator.Queue(plan.Id, fixtureA.Id, key, "official")).ExecutionId == a.ExecutionId, "Reservation retry created another execution.");
            await Reject(() => coordinator.Queue(plan.Id, fixtureA.Id, Guid.NewGuid(), "official"));
            Check((await store.FindExecutionAsync(a.ExecutionId))?.TournamentId == plan.Id, "Execution lookup was not committed with reservation.");
            var beforeChange = await Read(plan.Id);
            await Reject(() => coordinator.Configure(plan with { Maps = [assignment with { Seed = 5678 }] }, beforeChange.Revision));
            Check(await coordinator.Configure(plan, beforeChange.Revision) == beforeChange.Revision, "Unchanged tournament setup was rewritten.");
            // Old user sources need not remain accessible once the event copy is frozen.
            await sources.Delete(js.SourceKey);
            await Until(async () => (await Read(plan.Id)).Decisions.Any(d => d.GroupId == first.Id) &&
                (await games.PendingNotificationsAsync(tournamentOnly: true)).Length == 0);
            var completed = TournamentTransitions.Attempt(await Read(plan.Id), a.ExecutionId);
            var stoppedTrial = TournamentTransitions.Attempt(await Read(trialPlan.Id), priorityTrial.ExecutionId);
            Check(stoppedTrial.State == "test-finished" && stoppedTrial.Reason == "tournament-priority" &&
                stoppedTrial.CleanupConfirmed, "A long private trial prevented official execution or did not report priority cancellation.");
            var result = completed.Result!;
            var gameRecord = (await games.GetAsync(a.ExecutionId))!;
            Check(completed.State == "accepted" && result.Players.Length == 4 &&
                result.Players.Any(p => p.BotId.HasValue) && result.Players.Where(p => p.EntryId.HasValue).All(p => p.Timing?.TotalNs.HasValue == true),
                "Actual mixed tournament result was not adopted with participant identities and timing.");
            Check(gameRecord.Registration.Request.Tournament?.FixtureId == fixtureA.Id &&
                gameRecord.Progress.RandomSeed == "1234" && gameRecord.Result?.Verification == "verified", "Tournament identity or seeded engine evidence was lost.");
            async Task<ReplayPage> Replay(string position)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                while (true)
                {
                    try { return await executionClient.Read<ReplayPage>($"/internal/v1/game-records/{a.ExecutionId}/replay?version={result.ResultVersion}&{position}", deadline.Token); }
                    catch (ServiceFault fault) when (fault.Code == "replay_preparing") { await Task.Delay(100, deadline.Token); }
                }
            }
            async Task<bool> ReplayRejected()
            {
                try { await Replay("offset=0"); return false; }
                catch (ServiceFault fault) when (fault.Status == 409 && fault.Code == "replay_unavailable") { return true; }
            }
            var privateJournal = Path.Combine(settings.ExecutionRoot, "private-journals", a.ExecutionId + ".jsonl");
            // A failed initial scan must recover without a metadata change or restart.
            await using (var locked = new FileStream(privateJournal, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(await ReplayRejected(), "Locked replay journal was unexpectedly available.");
            var startReplay = await Replay("offset=0");
            var openingBoard = startReplay.Frames[0].Game;
            var openingPlayer = openingBoard.Players[0];
            var confused = JsonSerializer.SerializeToNode(new { player = openingPlayer.Id, turn = 1, facing = (openingPlayer.Facing + 1) % 4,
                action = new { type = "confused", from = openingPlayer.Position, to = openingPlayer.Position,
                    startedAt = openingBoard.ServerTime + 1, endsAt = openingBoard.ServerTime + 101 } }, Protocol.JsonOptions)!.AsObject();
            Check(SpectatorFrames.BeginAction(openingBoard, confused).Players[0].Facing == (openingPlayer.Facing + 1) % 4,
                "Confused replay action lost the recorded direction.");
            var endReplay = await Replay("atMs=" + startReplay.DurationMs.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            var midReplay = await Replay("atMs=" + (startReplay.DurationMs / 2).ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            Check(startReplay.Frames[0].TimeMs == 0 && startReplay.TotalFrames >= 2 && startReplay.Frames.Length <= 40 &&
                midReplay.Frames[0].TimeMs <= startReplay.DurationMs / 2 && endReplay.Frames[^1].Index == startReplay.TotalFrames - 1 &&
                endReplay.Frames[^1].Game.Status == "finished" &&
                endReplay.Frames[^1].Game.Players.Select(p => (p.Id, p.Score)).SequenceEqual(result.Players.OrderBy(p => p.PlayerId).Select(p => (p.PlayerId, p.Score))),
                "Replay start, middle or final board did not match the actual mixed-language game.");
            // The cache must verify the actual frame bytes even if length and mtime match.
            var originalJournal = await File.ReadAllTextAsync(privateJournal);
            var originalWriteTime = File.GetLastWriteTimeUtc(privateJournal);
            int startEvent = originalJournal.IndexOf("\"type\":\"started\"", StringComparison.Ordinal);
            int score = originalJournal.IndexOf("\"score\":0", startEvent, StringComparison.Ordinal) + "\"score\":".Length;
            Check(startEvent >= 0 && score >= startEvent && originalJournal[score] == '0', "Cannot locate the starting score in the test journal.");
            var changed = originalJournal[..score] + "9" + originalJournal[(score + 1)..];
            try
            {
                await File.WriteAllTextAsync(privateJournal, changed);
                File.SetLastWriteTimeUtc(privateJournal, originalWriteTime);
                Check(await ReplayRejected(), "Cached replay returned a modified frame with unchanged metadata.");
                File.SetLastWriteTimeUtc(privateJournal, originalWriteTime.AddSeconds(1));
                Check(await ReplayRejected(), "A rebuilt replay index accepted a modified journal.");
            }
            finally
            {
                await File.WriteAllTextAsync(privateJournal, originalJournal);
                File.SetLastWriteTimeUtc(privateJournal, originalWriteTime);
            }
            Check((await Replay("offset=0")).Frames[0].Game.Players.All(p => p.Score == 0), "Restored replay failed after corruption was repaired.");
            var replayJson = JsonSerializer.Serialize(startReplay, Protocol.JsonOptions);
            Check(!replayJson.Contains("\"logs\"") && !replayJson.Contains("\"mapId\"") && !replayJson.Contains("\"sourceKey\"") &&
                !replayJson.Contains("\"stats\"") && !replayJson.Contains("\"runId\""), "Private execution data leaked into a replay frame.");
            var after = await Read(plan.Id);
            Check(after.AssignedEntries[finalSlots[0].Id] == entries[0].Id && after.Decisions.Count(d => d.GroupId == first.Id) == 1,
                "Score adoption did not atomically populate the advancement slot.");
            Check(after.Notices.Count(n => n.ExecutionId == a.ExecutionId) == 1 && uncertain.Lost && gateway.AckCalls >= 2,
                "Lost Operations commit or game acknowledgement duplicated official results.");
            await Until(async () => TournamentTransitions.Attempt(await Read(plan.Id), a.ExecutionId).FinalizationComplete);
            Check(gateway.FirstPrepareState == "accepted" && gateway.LostPrepareReply &&
                gateway.ExecutionAcks.GetValueOrDefault(a.ExecutionId) >= 2 &&
                a.Participants.All(p => !File.Exists(new FileSourceStore(settings.ExchangeRoot).PathFor(p.Source.SourceKey))),
                "Preparation did not return independently or execution acknowledgement/source cleanup was lost after a retry.");
            Check(JsonSerializer.SerializeToNode(engine.ResourceStatus, Protocol.JsonOptions)!.Int("retainedExecutions") == 0 &&
                (await engine.GetAsync(a.ExecutionId)).Closed.Task.IsCompletedSuccessfully &&
                await games.FindExecutionByRequestAsync(a.RequestId) == a.ExecutionId &&
                (await engine.Accept((await Read(plan.Id)).Execution(a), default)).Closed.Task.IsCompletedSuccessfully,
                "Durably completed executions were retained in memory or re-admitted instead of loaded.");
            var localRequest = Path.Combine(settings.ExecutionRoot, "games", a.ExecutionId.ToString(), "request.json");
            File.Move(localRequest, localRequest + ".review-fixture");
            try
            {
                var archived = await engine.GetAsync(a.ExecutionId);
                Check(archived.Closed.Task.IsCompletedSuccessfully && archived.Result?.Text("outcome") == "finished" &&
                    (await engine.Accept((await Read(plan.Id)).Execution(a), default)).Closed.Task.IsCompletedSuccessfully,
                    "Completed execution identity or result was lost when its local request was archived.");
            }
            finally { File.Move(localRequest + ".review-fixture", localRequest); }

            var b = await coordinator.Queue(plan.Id, fixtureB.Id, Guid.NewGuid(), "official");
            using (resources.Reserve(limits.TournamentGame))
            {
                await coordinator.Reconcile(default);
                var waiting = TournamentTransitions.Attempt(await Read(plan.Id), b.ExecutionId);
                Check(waiting.State == "reserved" && waiting.Reason == "resource-waiting" && !waiting.ConnectionRetryPending,
                    "An official admission wait was reported as a connection failure.");
                await Reject(() => engine.Validate(new ValidationRequest(Guid.NewGuid(),
                    new ExecutionScope { Kind = "user", SubjectId = Guid.NewGuid() }, idle, "javascript"), default));
            }
            await Until(async () => await gateway.View(b.ExecutionId, default) is not null);
            await engine.Stop(engine.Get(b.ExecutionId), "server-shutdown");
            await Until(async () => (await Read(plan.Id)).Attempts.Any(a => a.FixtureId == fixtureB.Id && a.Number == 2));
            var restarted = (await Read(plan.Id)).Attempts.Single(a => a.FixtureId == fixtureB.Id && a.Number == 2);
            var invalid = TournamentTransitions.Attempt(await Read(plan.Id), b.ExecutionId);
            Check(invalid.State == "invalid" && invalid.CleanupConfirmed && restarted.ExecutionId != b.ExecutionId &&
                (await Read(plan.Id)).Execution(restarted).Tournament?.Seed == assignment.Seed,
                "A failed execution was not durably fenced before a same-condition replacement.");
            var staleRequest = (await Read(plan.Id)).Execution(b);
            var stale = Synthetic(staleRequest, verified: true);
            var staleNotice = new GameResultNotification(stale.Result!.NotificationId!.Value, b.ExecutionId, 1, now);
            var ignored = await store.ChangeAsync(plan.Id, s => TournamentTransitions.Adopt(s, b.ExecutionId, stale, staleNotice, now));
            Check(ignored == "ignored" && TournamentTransitions.Attempt(await Read(plan.Id), b.ExecutionId).State == "invalid",
                "A late old attempt replaced the current official result.");
            await Until(async () => (await Read(plan.Id)).Decisions.Any(d => d.GroupId == second.Id) &&
                (await games.PendingNotificationsAsync(tournamentOnly: true)).Length == 0);
            Check((await Read(plan.Id)).AssignedEntries[finalSlots[1].Id] == entries[2].Id, "Recovered execution did not fill the next slot.");
            await Until(async () => TournamentTransitions.Attempt(await Read(plan.Id), b.ExecutionId).FinalizationComplete);
            Check(gateway.ExecutionAcks.GetValueOrDefault(b.ExecutionId) >= 2 &&
                b.Participants.All(p => !File.Exists(new FileSourceStore(settings.ExchangeRoot).PathFor(p.Source.SourceKey))),
                "An invalidated attempt without an outbox notice did not retry cleanup.");

            // Actual JS and C# initialization failures on a map absent from the
            // finite preflight fixtures must not abort the other participants.
            var badJs = await Code("module.exports=class Player{initialize(n,c){this.c=c;}getName(){return this.c===7?42:'approved';}moveNext(){return -1;}}");
            var badCs = await Code("public class Player{private int cols; public void Initialize(int n,int c,int r){cols=c;}public string GetName(){return cols==7?null:\"approved\";}public int MoveNext(int[] map,int p,int[] items){return -1;}}", "csharp");
            var badSubmissions = plan.Submissions.ToArray();
            foreach (var (index, source) in new[] { (0, badJs), (1, badCs) })
                badSubmissions[index] = badSubmissions[index] with
                {
                    Source = await coordinator.FreezeSource(Guid.NewGuid(), source, badSubmissions[index].Language)
                };
            var badCells = new int[42];
            foreach (int cell in new[] { 16, 18, 23, 25 }) badCells[cell] = 10;
            var badPlan = plan with { Id = Guid.NewGuid(), Name = "Initialization failure isolation",
                Submissions = badSubmissions, Maps = [assignment with { Map = mapSnapshot with { Columns = 7, Rows = 6, Tiles = badCells } }] };
            await coordinator.Create(badPlan);
            var badAttempt = await coordinator.Queue(badPlan.Id, fixtureA.Id, Guid.NewGuid(), "official");
            await Until(async () => TournamentTransitions.Attempt(await Read(badPlan.Id), badAttempt.ExecutionId).State == "accepted", 90);
            var failedPlayers = TournamentTransitions.Attempt(await Read(badPlan.Id), badAttempt.ExecutionId).Result!.Players;
            Check(failedPlayers.Where(p => p.EntryId.HasValue).All(p => p.InitializationFailure is not null && p.Score == 0 && p.Timing?.Invoked == 0) &&
                failedPlayers.Where(p => p.BotId.HasValue).All(p => p.Timing?.Invoked > 0) &&
                (await games.GetAsync(badAttempt.ExecutionId))!.Result?.Verification == "verified",
                "A map-dependent initialization failure aborted a game or was not recorded per participant.");

            var cancelledTrial = await coordinator.Queue(trialPlan.Id, fixtureB.Id, Guid.NewGuid(), "test");
            gateway.AfterView = async (executionId, view) =>
            {
                if (executionId == cancelledTrial.ExecutionId && view?.Text("state") == "prepared")
                {
                    gateway.AfterView = null;
                    await store.ChangeAsync(trialPlan.Id, s => { TournamentTransitions.CancelTest(s, executionId, plan.AdministratorId, now); return true; });
                }
            };
            await Until(async () => TournamentTransitions.Attempt(await Read(trialPlan.Id), cancelledTrial.ExecutionId).State == "test-finished");
            Check(!gateway.Started.Contains(cancelledTrial.ExecutionId) &&
                (await games.GetAsync(cancelledTrial.ExecutionId))?.Result?.Result.Outcome == "aborted",
                "A stale prepared response started a trial after cancellation committed.");

            // The same map's administrator trial can never become an official result.
            var trial = await coordinator.Queue(plan.Id, fixtureA.Id, Guid.NewGuid(), "test");
            var trialRequest = (await Read(plan.Id)).Execution(trial);
            var trialRecord = Synthetic(trialRequest, verified: true);
            var trialNotice = new GameResultNotification(trialRecord.Result!.NotificationId!.Value, trial.ExecutionId, 1, now);
            Check(await store.ChangeAsync(plan.Id, s => TournamentTransitions.Adopt(s, trial.ExecutionId, trialRecord, trialNotice, now)) == "test" &&
                (await Read(plan.Id)).Decisions.Count == 2, "A test execution changed the official bracket.");

            // A trial reserved before the official start retains its inputs even
            // when the administrator removes its fixture and edits the draft.
            var draft = plan with { Id = Guid.NewGuid(), StartsAt = now.AddHours(2), SubmissionDeadline = now.AddHours(1) };
            await coordinator.Create(draft);
            var draftTrial = await coordinator.Queue(draft.Id, fixtureA.Id, Guid.NewGuid(), "test");
            var revisedId = Guid.NewGuid();
            var revised = draft.Submissions[0] with { Id = revisedId, Revision = 2,
                Source = await coordinator.FreezeSource(revisedId, idle, "javascript") };
            var draftEdited = draft with { StartsAt = now.AddHours(3), Maps = [], Fixtures = [],
                Submissions = [revised, ..draft.Submissions.Skip(1)] };
            await coordinator.Configure(draftEdited, (await Read(draft.Id)).Revision);
            await Until(async () => TournamentTransitions.Attempt(await Read(draft.Id), draftTrial.ExecutionId).FinalizationComplete);
            var archivedTrial = (await games.GetAsync(draftTrial.ExecutionId))!;
            Check(archivedTrial.Registration.Request.Tournament?.Seed == assignment.Seed &&
                archivedTrial.Registration.Request.Participants[0].Tournament?.SubmissionId == draft.Submissions[0].Id &&
                (await Read(draft.Id)).Plan.Maps.Length == 0 && (await Read(draft.Id)).Decisions.Count == 0,
                "A draft edit rewrote, prevented or officially counted an already reserved test execution.");
            await coordinator.Configure(draftEdited with { Name = "Draft after test" }, (await Read(draft.Id)).Revision);
            var legacyDraft = new TournamentState(draft);
            var legacyTrial = TournamentTransitions.Reserve(legacyDraft, fixtureA.Id, Guid.NewGuid(), "test", now) with { TestInputs = null };
            legacyDraft.Attempts[0] = legacyTrial;
            TournamentTransitions.Configure(legacyDraft, draftEdited, legacyDraft.Revision);
            Check(legacyDraft.Execution(legacyDraft.Attempts[0]).Tournament?.Seed == assignment.Seed &&
                legacyDraft.FrozenSources(legacyDraft.Attempts[0])[0] == draft.Submissions[0].Source,
                "A pre-upgrade trial lost its original map or code after an edit.");

            // Two maps for the same tied entrants cannot be reserved concurrently.
            var tieMap1 = assignment with { Id = Guid.NewGuid(), Kind = "tiebreak", Leg = 1, Map = mapSnapshot with { Id = "tie-1", Tiles = cells.Select(value => value == 10 ? 30 : value).ToArray() } };
            var tieMap2 = assignment with { Id = Guid.NewGuid(), Kind = "tiebreak", Leg = 2, Map = mapSnapshot with { Id = "tie-2", Tiles = cells.Select(value => value == 10 ? 100 : value).ToArray() } };
            var tieFixture1 = fixtureA with { Id = Guid.NewGuid(), Kind = "tiebreak", Leg = 1, MapId = tieMap1.Id };
            var tieFixture2 = fixtureA with { Id = Guid.NewGuid(), Kind = "tiebreak", Leg = 2, MapId = tieMap2.Id };
            var tieState = new TournamentState(plan with { Maps = [assignment, tieMap1, tieMap2], Fixtures = [fixtureA, fixtureB, tieFixture1, tieFixture2] });
            var tied = TournamentTransitions.Reserve(tieState, fixtureA.Id, Guid.NewGuid(), "official", now);
            TournamentTransitions.Adopt(tieState, tied.ExecutionId, Synthetic(tieState.Execution(tied), verified: true, tie: true), null, now);
            var decisionMatch = TournamentTransitions.Reserve(tieState, tieFixture1.Id, Guid.NewGuid(), "official", now);
            await Reject(() => Task.FromResult(TournamentTransitions.Reserve(tieState, tieFixture2.Id, Guid.NewGuid(), "official", now)));
            var replacement = TournamentTransitions.Invalidate(tieState, decisionMatch.ExecutionId, "server-shutdown", now, 1, true)!;
            Check(replacement.FixtureId == tieFixture1.Id && replacement.ExecutionId != decisionMatch.ExecutionId,
                "The tiebreak reservation blocked a legitimate replacement of the same fixture.");
            await Reject(() => Task.FromResult(TournamentTransitions.Reserve(tieState, tieFixture2.Id, Guid.NewGuid(), "official", now)));
            // A database written before the reservation fix could already have
            // two live attempts. Only the first certified result may be adopted.
            var legacyDuplicate = replacement with { ExecutionId = Guid.NewGuid(), RequestId = Guid.NewGuid(), FixtureId = tieFixture2.Id, Number = 1,
                Participants = replacement.Participants.Select(p => p with { RunId = Guid.NewGuid(), Source = p.Source with { SourceKey = Guid.NewGuid() } }).ToArray() };
            tieState.Attempts.Add(legacyDuplicate);
            Check(TournamentTransitions.Adopt(tieState, replacement.ExecutionId, Synthetic(tieState.Execution(replacement), verified: true), null, now) == "accepted" &&
                TournamentTransitions.Adopt(tieState, legacyDuplicate.ExecutionId, Synthetic(tieState.Execution(legacyDuplicate), verified: true), null, now) == "ignored" &&
                TournamentTransitions.Attempt(tieState, legacyDuplicate.ExecutionId).State == "invalid",
                "Two previously reserved tiebreak attempts were both accepted.");

            // A definitive admission rejection is fenced and needs operator
            // review, with all staged code removed after confirmed termination.
            var rejectedPlan = plan with { Id = Guid.NewGuid() };
            await coordinator.Create(rejectedPlan);
            var rejected = await coordinator.Queue(rejectedPlan.Id, fixtureA.Id, Guid.NewGuid(), "official");
            gateway.RejectPrepareId = rejected.ExecutionId;
            await Until(async () => TournamentTransitions.Attempt(await Read(rejectedPlan.Id), rejected.ExecutionId).FinalizationComplete);
            var rejectedState = await Read(rejectedPlan.Id);
            Check(rejectedState.Attempts.Count == 1 && rejectedState.Attempts[0].State == "needs-review" &&
                rejectedState.Attempts[0].CleanupConfirmed && gateway.RejectedPrepareCalls == 1 &&
                rejected.Participants.All(p => !File.Exists(new FileSourceStore(settings.ExchangeRoot).PathFor(p.Source.SourceKey))),
                "A permanent admission rejection retried or failed to fence and clean its exchange files.");

            var missingId = Guid.NewGuid();
            var missingSource = await coordinator.FreezeSource(missingId, idle, "javascript");
            var missingPlan = plan with { Id = Guid.NewGuid(), Submissions =
                [plan.Submissions[0] with { Id = missingId, Source = missingSource }, ..plan.Submissions.Skip(1)] };
            await coordinator.Create(missingPlan);
            var missing = await coordinator.Queue(missingPlan.Id, fixtureA.Id, Guid.NewGuid(), "official");
            await new FileSourceStore(Path.Combine(settings.DataRoot, "tournament-sources"), preserveLanguageExtension: true).Delete(missingId);
            await Until(async () => TournamentTransitions.Attempt(await Read(missingPlan.Id), missing.ExecutionId).FinalizationComplete);
            Check((await Read(missingPlan.Id)).Attempts is [{ State: "needs-review", Reason: "frozen-source-unavailable" }],
                "A missing immutable source was retried indefinitely or replaced by another execution.");

            // A four-player official fixture must support four C# entrants under
            // the same game resource profile as mixed and JavaScript fixtures.
            var fourSubmissions = submissions.ToArray();
            for (int i = 0; i < 4; i++)
            {
                var id = Guid.NewGuid();
                fourSubmissions[i] = fourSubmissions[i] with { Id = id, Language = "csharp", Source = await coordinator.FreezeSource(id, cs, "csharp") };
            }
            var fourSlots = firstSlots.Select((slot, i) => slot with { EntryId = entries[i].Id, BotId = null }).ToArray();
            var fourPlan = plan with { Id = Guid.NewGuid(), Submissions = fourSubmissions, Rounds = [round], Groups = [first],
                Slots = fourSlots, Fixtures = [fixtureA] };
            await coordinator.Create(fourPlan);
            var four = await coordinator.Queue(fourPlan.Id, fixtureA.Id, Guid.NewGuid(), "official");
            await Until(async () => TournamentTransitions.Attempt(await Read(fourPlan.Id), four.ExecutionId).State == "accepted", seconds: 90);
            Check(TournamentTransitions.Attempt(await Read(fourPlan.Id), four.ExecutionId).Result!.Players.All(p => p.EntryId.HasValue && p.Timing?.TotalNs.HasValue == true),
                "Four C# entrants did not complete a game with measured calls.");

            // A score-only qualifier is retained; only the ranking stage may
            // ask for a same-condition rerun when its timing actually matters.
            var qualification = new TournamentRound(Guid.NewGuid(), "qualifier", 0);
            var qGroup = new TournamentGroup(Guid.NewGuid(), qualification.Id, 0, 0);
            TournamentSlot[] qSlots = [new(Guid.NewGuid(), qGroup.Id, 0, "pengko", EntryId: entries[0].Id),
                .. bots.Select((bot, i) => new TournamentSlot(Guid.NewGuid(), qGroup.Id, i + 1, "kobi", BotId: bot.Id))];
            var qMap = assignment with { Id = Guid.NewGuid(), RoundId = qualification.Id, Kind = "qualifier" };
            var qFixture = new TournamentFixture(Guid.NewGuid(), qGroup.Id, qMap.Id, "qualifier", 1, qSlots.Select(s => s.Id).ToArray());
            var qualifierEntries = entries.ToList();
            var qualifierSubmissions = submissions.ToList();
            for (int i = entries.Length; i < 65; i++)
            {
                var entry = new TournamentEntry(Guid.NewGuid(), Guid.NewGuid(), "Entry " + i);
                qualifierEntries.Add(entry);
                var id = Guid.NewGuid();
                qualifierSubmissions.Add(new(id, entry.Id, Guid.NewGuid().ToString(), 1, "Frozen " + i, "javascript",
                    await coordinator.FreezeSource(id, idle, "javascript"), now.AddMinutes(-5), i + 1));
            }
            var qPlan = plan with { Id = Guid.NewGuid(), Entries = qualifierEntries.ToArray(), Submissions = qualifierSubmissions.ToArray(),
                Rounds = [qualification], Groups = [qGroup], Slots = qSlots, Maps = [qMap], Fixtures = [qFixture] };
            await coordinator.Create(qPlan);
            var q = await coordinator.Queue(qPlan.Id, qFixture.Id, Guid.NewGuid(), "official");
            var qRequest = (await Read(qPlan.Id)).Execution(q);
            var qRecord = Synthetic(qRequest, verified: false);
            await store.ChangeAsync(qPlan.Id, s => TournamentTransitions.Adopt(s, q.ExecutionId, qRecord, null, now));
            Check(TournamentTransitions.Attempt(await Read(qPlan.Id), q.ExecutionId).Result is { TimingVerified: false } scoreOnly &&
                scoreOnly.Players.All(p => p.Timing is null) && (await Read(qPlan.Id)).Decisions.Count == 0,
                "Score-only qualification fabricated timing or premature placement.");
            await Until(async () => TournamentTransitions.Attempt(await Read(qPlan.Id), q.ExecutionId).FinalizationComplete);
            Check(gateway.ExecutionAcks.GetValueOrDefault(q.ExecutionId) >= 2,
                "A score-only accepted result lost its execution acknowledgement after failure.");
            var replayKey = Guid.NewGuid();
            var replay = await coordinator.ReplayForTiming(qPlan.Id, q.ExecutionId, replayKey, [entries[0].Id]);
            Check(replay.ExecutionId != q.ExecutionId &&
                (await coordinator.ReplayForTiming(qPlan.Id, q.ExecutionId, replayKey, [entries[0].Id])).ExecutionId == replay.ExecutionId &&
                TournamentTransitions.Attempt(await Read(qPlan.Id), q.ExecutionId).Result is not null,
                "Timing replay was not idempotent or lost the original score.");
            var recoveredRecord = Synthetic((await Read(qPlan.Id)).Execution(replay), verified: true);
            recoveredRecord = recoveredRecord with { Ingestion = new("recording-error", "request-recovery-failed", null, now) };
            var recoveredNotice = new GameResultNotification(recoveredRecord.Result!.NotificationId!.Value, replay.ExecutionId, 1, now);
            Check(await store.ChangeAsync(qPlan.Id, state => TournamentTransitions.Adopt(state, replay.ExecutionId, recoveredRecord, recoveredNotice, now)) == "accepted",
                "A sealed game DB result was discarded because its recovered host request was quarantined.");
            await Reject(() => coordinator.ReplayForTiming(plan.Id, a.ExecutionId, Guid.NewGuid(), [entries[0].Id]));

            // A malformed response must not fault the hosted coordinator.
            int polls = gateway.NotificationPolls;
            gateway.MalformedNotification = true;
            await coordinator.StartAsync(default);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (gateway.NotificationPolls < polls + 2) await Task.Delay(100, deadline.Token);
                Check(coordinator.ExecuteTask?.IsFaulted == false, "Malformed result notifications stopped the background worker.");
            }
            finally { await coordinator.StopAsync(default); }
            await TournamentEventChecks.Run(root, mode, config, settings, content, accountDb, sources, store,
                coordinator, gateway, backendSettings);
            await TournamentCompetitionChecks.Run(store, content, mode);
            await TournamentMainRoundChecks.Run(store, content, mode);
        }
        finally { await app.StopAsync(); await engine.StopAsync(default); await ingestion.StopAsync(default); await csharp.StopAsync(default); await hosts.StopAsync(default); }
        Console.WriteLine($"Tournament {mode}: {checks} checks passed, including real mixed-language execution, failed-attempt replacement and uncertain result commits.");
    }

    private static GameRecordHeader Synthetic(ExecutionRequest request, bool verified, bool tie = false)
    {
        var at = DateTimeOffset.UtcNow;
        var state = new GameIngestionState(verified ? "complete" : "recording-unverified", null, null, at, ScoreVerified: true);
        var result = new FinalExecutionResult
        {
            ContractVersion = 1, MatchId = request.MatchId, ResultVersion = 1, Outcome = "finished", Reason = "coins-collected",
            Recording = new() { Status = verified ? "complete" : "partial", Key = request.MatchId.ToString(), DurableThroughSeq = 10 },
            Scores = request.Participants.Select(p => new ParticipantScore(p.PlayerId, tie ? 10 : 10 + p.PlayerId)).ToArray(),
            OfficialTiming = verified ? request.Participants.Select(p => new ParticipantOfficialTiming(p.PlayerId, p.RunId, 1, 1, 0, 1000, 1000)).ToArray() : null
        };
        return new(new(request, at), new("finished"), request.Participants.Select(p => new GameParticipant(p)).ToArray(), 10,
            new(result, verified ? "verified" : "imported", at, verified ? Guid.NewGuid() : null, state), state);
    }

    private sealed class TestGateway(ITournamentExecutionGateway inner) : ITournamentExecutionGateway
    {
        public int AckCalls;
        public Dictionary<Guid, int> ExecutionAcks { get; } = [];
        public string? FirstPrepareState;
        public bool LostPrepareReply;
        public Guid RejectPrepareId;
        public int RejectedPrepareCalls;
        public volatile bool MalformedNotification;
        public volatile int NotificationPolls;
        public Func<Guid, JsonObject?, Task>? AfterView;
        public HashSet<Guid> Started { get; } = [];
        public Task<GameRecordHeader?> Record(Guid id, CancellationToken token) => inner.Record(id, token);
        public Task<GameStoredResult?> Result(Guid id, int version, CancellationToken token) => inner.Result(id, version, token);
        public Task<GameResultNotification[]> Notifications(CancellationToken token)
        {
            NotificationPolls++;
            if (MalformedNotification)
            {
                MalformedNotification = false;
                throw new JsonException("Simulated malformed response.");
            }
            return inner.Notifications(token);
        }
        public async Task Acknowledge(GameResultNotification notice, CancellationToken token)
        {
            if (++AckCalls == 1) throw new ServiceFault(503, "Simulated lost acknowledgement.");
            await inner.Acknowledge(notice, token);
        }
        public async Task<JsonObject?> View(Guid id, CancellationToken token)
        {
            var value = await inner.View(id, token);
            if (AfterView is { } action) await action(id, value);
            return value;
        }
        public async Task<JsonObject> Prepare(ExecutionRequest request, CancellationToken token)
        {
            if (request.MatchId == RejectPrepareId)
            {
                RejectedPrepareCalls++;
                throw new ServiceFault(400, "Simulated definitive admission rejection.", Protocol.AdmissionRejectedCode);
            }
            var result = await inner.Prepare(request, token);
            if (!LostPrepareReply)
            {
                FirstPrepareState = result.Text("state");
                LostPrepareReply = true;
                throw new ServiceFault(503, "Simulated lost prepare reply.");
            }
            return result;
        }
        public Task Start(ExecutionRequest request, CancellationToken token)
        {
            Started.Add(request.MatchId);
            return inner.Start(request, token);
        }
        public Task Fence(ExecutionRequest request, CancellationToken token, string reason = "server-shutdown") => inner.Fence(request, token, reason);
        public Task AcknowledgeExecution(ExecutionRequest request, CancellationToken token)
        {
            var count = ExecutionAcks.GetValueOrDefault(request.MatchId) + 1;
            ExecutionAcks[request.MatchId] = count;
            if (count == 1) throw new ServiceFault(503, "Simulated lost execution acknowledgement.");
            return inner.AcknowledgeExecution(request, token);
        }
    }

    private sealed class UncertainTournamentStore(ITournamentStore inner) : ITournamentStore
    {
        public bool Lost;
        public Task CreateAsync(TournamentPlan plan, CancellationToken token = default, TournamentEventSettings? eventSettings = null) => inner.CreateAsync(plan, token, eventSettings);
        public Task<TournamentState?> GetAsync(Guid id, CancellationToken token = default) => inner.GetAsync(id, token);
        public Task<TournamentState[]> ListAsync(CancellationToken token = default) => inner.ListAsync(token);
        public Task<Guid[]> DueRegistrationsAsync(DateTimeOffset now, CancellationToken token = default) => inner.DueRegistrationsAsync(now, token);
        public Task<Guid[]> QualificationCandidatesAsync(DateTimeOffset now, CancellationToken token = default) => inner.QualificationCandidatesAsync(now, token);
        public Task<Guid[]> MainRoundCandidatesAsync(DateTimeOffset now, CancellationToken token = default) => inner.MainRoundCandidatesAsync(now, token);
        public Task<TournamentBanner?> GetBannerAsync(CancellationToken token = default) => inner.GetBannerAsync(token);
        public Task SetBannerAsync(TournamentBanner? banner, CancellationToken token = default) => inner.SetBannerAsync(banner, token);
        public Task<TournamentExecutionIndex?> FindExecutionAsync(Guid id, CancellationToken token = default) => inner.FindExecutionAsync(id, token);
        public Task<TournamentExecutionIndex[]> PendingAsync(int limit = 32, CancellationToken token = default, Guid[]? excludedTournaments = null) =>
            inner.PendingAsync(limit, token, excludedTournaments);
        public Task<bool> HasExecutionsAsync(CancellationToken token = default) => inner.HasExecutionsAsync(token);
        public Task<(TournamentState State, TournamentSubmissionReceipt? Receipt)> ChangeSubmissionAsync(Guid id, Guid userId,
            Guid requestId, Func<TournamentState, TournamentSubmissionReceipt?, TournamentSubmissionReceipt?> change, CancellationToken token = default) =>
            inner.ChangeSubmissionAsync(id, userId, requestId, change, token);
        public Task<TournamentSubmission?> FindSubmissionVersionAsync(Guid id, Guid userId, string algorithmId, int revision,
            string language, string sourceHash, CancellationToken token = default) =>
            inner.FindSubmissionVersionAsync(id, userId, algorithmId, revision, language, sourceHash, token);
        public async Task<T> ChangeAsync<T>(Guid id, Func<TournamentState, T> change, CancellationToken token = default)
        {
            bool adopted = false;
            var result = await inner.ChangeAsync(id, state =>
            {
                int before = state.Notices.Count;
                var value = change(state);
                adopted = state.Notices.Skip(before).Any(notice => notice.Disposition == "accepted");
                return value;
            }, token);
            if (!Lost && adopted)
            {
                Lost = true;
                throw new ServiceFault(503, "Simulated Operations commit reply lost.", ServiceFault.StorageCommitUncertain);
            }
            return result;
        }
    }
}
