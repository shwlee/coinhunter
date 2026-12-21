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
        web.Services.AddSingleton(settings); web.Services.AddSingleton<IGameRecordStore>(games);
        web.Services.AddSingleton(new AlgorithmLanguages(config));
        web.Services.AddHttpClient("execution", client => client.Timeout = TimeSpan.FromSeconds(40));
        await using var app = web.Build();
        app.UseBackendFoundation(backendSettings);
        await app.StartAsync();
        using var unauthorizedClient = new HttpClient();
        using var denied = await unauthorizedClient.GetAsync(new Uri(url, "/internal/v1/game-records/notifications?tournamentOnly=true"));
        Check(denied.StatusCode == HttpStatusCode.Unauthorized, "The private game result API accepted an unauthenticated request.");
        var gateway = new TestGateway(new TournamentExecutionGateway(new ExecutionClient(app.Services.GetRequiredService<IHttpClientFactory>(), backendSettings)));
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
            var result = completed.Result!;
            var gameRecord = (await games.GetAsync(a.ExecutionId))!;
            Check(completed.State == "accepted" && result.Players.Length == 4 &&
                result.Players.Any(p => p.BotId.HasValue) && result.Players.Where(p => p.EntryId.HasValue).All(p => p.Timing?.TotalNs.HasValue == true),
                "Actual mixed tournament result was not adopted with participant identities and timing.");
            Check(gameRecord.Registration.Request.Tournament?.FixtureId == fixtureA.Id &&
                gameRecord.Progress.RandomSeed == "1234" && gameRecord.Result?.Verification == "verified", "Tournament identity or seeded engine evidence was lost.");
            var after = await Read(plan.Id);
            Check(after.AssignedEntries[finalSlots[0].Id] == entries[0].Id && after.Decisions.Count(d => d.GroupId == first.Id) == 1,
                "Score adoption did not atomically populate the advancement slot.");
            Check(after.Notices.Count(n => n.ExecutionId == a.ExecutionId) == 1 && uncertain.Lost && gateway.AckCalls >= 2,
                "Lost Operations commit or game acknowledgement duplicated official results.");

            var b = await coordinator.Queue(plan.Id, fixtureB.Id, Guid.NewGuid(), "official");
            await coordinator.Reconcile(default);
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

            // The same map's administrator trial can never become an official result.
            var trial = await coordinator.Queue(plan.Id, fixtureA.Id, Guid.NewGuid(), "test");
            var trialRequest = (await Read(plan.Id)).Execution(trial);
            var trialRecord = Synthetic(trialRequest, verified: true);
            var trialNotice = new GameResultNotification(trialRecord.Result!.NotificationId!.Value, trial.ExecutionId, 1, now);
            Check(await store.ChangeAsync(plan.Id, s => TournamentTransitions.Adopt(s, trial.ExecutionId, trialRecord, trialNotice, now)) == "test" &&
                (await Read(plan.Id)).Decisions.Count == 2, "A test execution changed the official bracket.");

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
        }
        finally { await app.StopAsync(); await engine.StopAsync(default); await ingestion.StopAsync(default); await csharp.StopAsync(default); await hosts.StopAsync(default); }
        Console.WriteLine($"Tournament {mode}: {checks} checks passed, including real mixed-language execution, failed-attempt replacement and uncertain result commits.");
    }

    private static GameRecordHeader Synthetic(ExecutionRequest request, bool verified)
    {
        var at = DateTimeOffset.UtcNow;
        var state = new GameIngestionState(verified ? "complete" : "recording-unverified", null, null, at, ScoreVerified: true);
        var result = new FinalExecutionResult
        {
            ContractVersion = 1, MatchId = request.MatchId, ResultVersion = 1, Outcome = "finished", Reason = "coins-collected",
            Recording = new() { Status = verified ? "complete" : "partial", Key = request.MatchId.ToString(), DurableThroughSeq = 10 },
            Scores = request.Participants.Select(p => new ParticipantScore(p.PlayerId, 10 + p.PlayerId)).ToArray(),
            OfficialTiming = verified ? request.Participants.Select(p => new ParticipantOfficialTiming(p.PlayerId, p.RunId, 1, 1, 0, 1000, 1000)).ToArray() : null
        };
        return new(new(request, at), new("finished"), request.Participants.Select(p => new GameParticipant(p)).ToArray(), 10,
            new(result, verified ? "verified" : "imported", at, verified ? Guid.NewGuid() : null, state), state);
    }

    private sealed class TestGateway(ITournamentExecutionGateway inner) : ITournamentExecutionGateway
    {
        public int AckCalls;
        public Task<GameRecordHeader?> Record(Guid id, CancellationToken token) => inner.Record(id, token);
        public Task<GameStoredResult?> Result(Guid id, int version, CancellationToken token) => inner.Result(id, version, token);
        public Task<GameResultNotification[]> Notifications(CancellationToken token) => inner.Notifications(token);
        public async Task Acknowledge(GameResultNotification notice, CancellationToken token)
        {
            if (++AckCalls == 1) throw new ServiceFault(503, "Simulated lost acknowledgement.");
            await inner.Acknowledge(notice, token);
        }
        public Task<JsonObject?> View(Guid id, CancellationToken token) => inner.View(id, token);
        public Task<JsonObject> Prepare(ExecutionRequest request, CancellationToken token) => inner.Prepare(request, token);
        public Task Start(ExecutionRequest request, CancellationToken token) => inner.Start(request, token);
        public Task Fence(ExecutionRequest request, CancellationToken token) => inner.Fence(request, token);
        public Task AcknowledgeExecution(ExecutionRequest request, CancellationToken token) => inner.AcknowledgeExecution(request, token);
    }

    private sealed class UncertainTournamentStore(ITournamentStore inner) : ITournamentStore
    {
        public bool Lost;
        public Task CreateAsync(TournamentPlan plan, CancellationToken token = default) => inner.CreateAsync(plan, token);
        public Task<TournamentState?> GetAsync(Guid id, CancellationToken token = default) => inner.GetAsync(id, token);
        public Task<TournamentExecutionIndex?> FindExecutionAsync(Guid id, CancellationToken token = default) => inner.FindExecutionAsync(id, token);
        public Task<TournamentExecutionIndex[]> PendingAsync(int limit = 32, CancellationToken token = default) => inner.PendingAsync(limit, token);
        public Task<bool> HasExecutionsAsync(CancellationToken token = default) => inner.HasExecutionsAsync(token);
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
