using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Operations.Api.Controllers;
using CoinHunter.Operations.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

internal static class TournamentEventChecks
{
    public static async Task Run(string root, string mode, IConfiguration config, StorageSettings settings, GameContent content,
        IAccountStore? postgres, FileSourceStore sources, ITournamentStore store, TournamentCoordinator coordinator,
        ITournamentExecutionGateway gateway, BackendSettings engineSettings)
    {
        int checks = 0;
        void Check(bool condition, string error) { if (!condition) throw new Exception(error); checks++; }
        using var local = postgres is null ? new FileAccountStore(settings) : null;
        IAccountStore accountsStore = postgres ?? local!;
        var accounts = new AccountService(accountsStore, sources);
        var admin = await accounts.Login("event-admin@company.test");
        await accountsStore.Change(data =>
        {
            JsonData.Find(data, "users", admin.Text("id"))["role"] = "admin";
            return Task.FromResult(true);
        }, "users");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(); var url = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"); listener.Stop();
        var settingsHttp = new BackendSettings { Service = Protocol.OperationsService, ListenUrl = url, PublicUrl = url,
            ExecutionUrl = engineSettings.ListenUrl, InternalServiceKey = engineSettings.InternalServiceKey, TrustedProxies = [] };
        var web = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = typeof(TournamentsController).Assembly.GetName().Name,
            EnvironmentName = "Development", ContentRootPath = root });
        web.Configuration.AddConfiguration(config).AddInMemoryCollection(new Dictionary<string, string?> { ["AUTH_MODE"] = "mock" });
        web.AddBackendFoundation(settingsHttp);
        web.Services.AddControllers().AddApplicationPart(typeof(TournamentsController).Assembly);
        web.Services.AddSingleton(settings); web.Services.AddSingleton(content); web.Services.AddSingleton(accounts);
        web.Services.AddSingleton(accountsStore); web.Services.AddSingleton<ISourceStore>(sources); web.Services.AddSingleton(store);
        web.Services.AddSingleton(coordinator); web.Services.AddSingleton(gateway);
        web.Services.AddSingleton<IMapStore>(OperationsStorage.Maps(settings, content, accountsStore));
        web.Services.AddSingleton<AlgorithmLanguages>(); web.Services.AddSingleton<ExecutionClient>();
        web.Services.AddSingleton<SessionService>(); web.Services.AddSingleton<GoogleAuthentication>();
        web.Services.AddSingleton<IGoogleIdentityVerifier, GoogleIdentityVerifier>(); web.Services.AddSingleton<RequestInput>();
        web.Services.AddSingleton<AlgorithmValidationService>(); web.Services.AddSingleton<MatchService>(); web.Services.AddSingleton<TournamentEventService>();
        web.Services.AddSingleton<TournamentSpectatingService>(); web.Services.AddSingleton<StreamAdmission>();
        web.Services.AddHttpClient("execution", c => c.Timeout = TimeSpan.FromSeconds(120));
        web.Services.AddHttpClient("execution-candidate-validation", c => c.Timeout = TimeSpan.FromSeconds(120));
        await using var app = web.Build(); app.UseBackendFoundation(settingsHttp); await app.StartAsync();
        using var guest = new HttpClient { BaseAddress = url };
        async Task<HttpClient> Login(string email)
        {
            var client = new HttpClient(new HttpClientHandler { CookieContainer = new CookieContainer() }) { BaseAddress = url, Timeout = TimeSpan.FromSeconds(150) };
            using var reply = await client.PostAsJsonAsync("/api/auth/mock", new { email });
            if (!reply.IsSuccessStatusCode) throw new Exception("Mock login failed: " + await reply.Content.ReadAsStringAsync());
            return client;
        }
        using var owner = await Login("event-admin@company.test");
        using var first = await Login("developer@company.test");
        using var second = await Login("tester@company.test");
        async Task<JsonObject> Send(HttpClient client, HttpMethod method, string endpoint, object? body = null, HttpStatusCode expected = HttpStatusCode.OK)
        {
            using var request = new HttpRequestMessage(method, endpoint);
            if (body is not null) request.Content = JsonContent.Create(body, options: Protocol.JsonOptions);
            using var reply = await client.SendAsync(request);
            string json = await reply.Content.ReadAsStringAsync();
            if (reply.StatusCode != expected) throw new Exception($"{method} {endpoint}: expected {expected}, received {reply.StatusCode}: {json}");
            return JsonNode.Parse(json)!.AsObject();
        }
        async Task<JsonObject> Code(HttpClient client, string name, string code, string language = "javascript")
        {
            using var body = new StringContent(code, Encoding.UTF8, "text/plain");
            using var reply = await client.PostAsync($"/api/algorithms?name={name}&language={language}", body);
            string json = await reply.Content.ReadAsStringAsync();
            if (reply.StatusCode != HttpStatusCode.Created) throw new Exception("Code validation failed: " + json);
            return JsonNode.Parse(json)!.AsObject();
        }
        try
        {
            const string js = "module.exports=class{initialize(n,c){this.c=c;}getName(){return 'trial';}moveNext(m,p){let t=m.findIndex(v=>v>0);if(t<0)return -1;let x=p%this.c,tx=t%this.c;return x<tx?2:x>tx?0:p<t?3:1;}}";
            const string cs = "public class Player{public void Initialize(int n,int c,int r){}public string GetName(){return \"entry\";}public int MoveNext(int[] map,int p,int[] items){return -1;}}";
            var ownCode = await Code(owner, "admin-test", js);
            var firstCode = await Code(first, "first", js);
            var secondCode = await Code(second, "second", cs, "csharp");
            var replacementCode = await Code(first, "replacement", js);
            var id = Guid.NewGuid(); string adminPath = $"/api/admin/tournaments/{id}"; string publicPath = $"/api/tournaments/{id}";
            var now = DateTimeOffset.UtcNow;
            var input = new TournamentSettingsRequest(id, 0, "Event HTTP check", "Private event", now.AddMinutes(-1), now.AddMinutes(5), now.AddHours(1), null);
            async Task<HttpStatusCode> Raw(HttpClient client, HttpMethod method, string path, string data, bool chunked = false)
            {
                using var request = new HttpRequestMessage(method, path) { Content = new StringContent(data, Encoding.UTF8, "application/json") };
                if (chunked) request.Headers.TransferEncodingChunked = true;
                using var response = await client.SendAsync(request);
                return response.StatusCode;
            }
            var malformed = "{\"name\":\"" + new string('x', 128 * 1024);
            foreach (var endpoint in new[] {
                (HttpMethod.Post, "/api/admin/tournaments"), (HttpMethod.Put, adminPath + "/settings"),
                (HttpMethod.Put, adminPath + "/publication"), (HttpMethod.Put, adminPath + "/schedule"),
                (HttpMethod.Post, adminPath + "/operations/resolve-review"),
                (HttpMethod.Post, adminPath + "/tests"), (HttpMethod.Put, "/api/admin/tournaments/banner"),
                (HttpMethod.Post, adminPath + "/maps") })
            {
                Check(await Raw(guest, endpoint.Item1, endpoint.Item2, malformed) == HttpStatusCode.Unauthorized &&
                    await Raw(first, endpoint.Item1, endpoint.Item2, malformed) == HttpStatusCode.Forbidden,
                    "An administrator endpoint parsed an unauthorized request body.");
            }
            Check(await Raw(guest, HttpMethod.Post, publicPath + "/submissions", malformed) == HttpStatusCode.Unauthorized,
                "Submission parsed an unauthenticated request body.");
            Check(await Raw(owner, HttpMethod.Post, "/api/admin/tournaments", malformed) == HttpStatusCode.RequestEntityTooLarge &&
                await Raw(owner, HttpMethod.Post, "/api/admin/tournaments", malformed, chunked: true) == HttpStatusCode.RequestEntityTooLarge &&
                await Raw(owner, HttpMethod.Post, "/api/admin/tournaments", "{") == HttpStatusCode.BadRequest,
                "Administrator JSON body limits or malformed JSON handling failed.");
            await Send(first, HttpMethod.Post, "/api/admin/tournaments", input, HttpStatusCode.Forbidden);
            var created = await Send(owner, HttpMethod.Post, "/api/admin/tournaments", input, HttpStatusCode.Created);
            await Send(guest, HttpMethod.Get, publicPath, expected: HttpStatusCode.Unauthorized);
            await Send(first, HttpMethod.Get, publicPath, expected: HttpStatusCode.NotFound);
            var defaults = content.Defaults; defaults["actionMs"] = 100; defaults["runningTimeMs"] = 10000; defaults["itemFirstMs"] = 10000;
            var cells = new int[36]; foreach (int cell in new[] { 14, 15, 20, 21 }) cells[cell] = 10;
            var mapInput = new { name = "secret-map-name", description = "", columns = 6, rows = 6, tiles = cells, settings = defaults };
            var mapReply = await Send(owner, HttpMethod.Post, adminPath + "/maps", mapInput);
            string mapId = mapReply["map"].Text("id"); int mapRevision = mapReply["map"].Int("revision");
            await Send(first, HttpMethod.Get, adminPath + "/maps/" + mapId + "/draft", expected: HttpStatusCode.Forbidden);
            var publicMaps = await Send(first, HttpMethod.Get, "/api/maps");
            Check(!publicMaps.ToJsonString().Contains(mapId), "Private tournament map leaked into public map registry.");
            var detail = await Send(owner, HttpMethod.Get, adminPath);
            var assignment = new TournamentMapAssignmentRequest("round16", "regular", 1, mapId, mapRevision, false, false, 42);
            detail = await Send(owner, HttpMethod.Put, adminPath + "/schedule", new { expectedRevision = detail["revision"]!.GetValue<long>(), assignments = new[] { assignment } });
            var duplicateMap = await Send(owner, HttpMethod.Post, adminPath + "/maps",
                new { name = "different id, same tiles", description = "", columns = 6, rows = 6, tiles = cells, settings = defaults });
            detail = await Send(owner, HttpMethod.Get, adminPath);
            var duplicateAssignment = assignment with { Round = "quarterfinal", MapId = duplicateMap["map"].Text("id"), Revision = duplicateMap["map"].Int("revision"), Seed = 99 };
            await Send(owner, HttpMethod.Put, adminPath + "/schedule",
                new { expectedRevision = detail["revision"]!.GetValue<long>(), assignments = new[] { assignment, duplicateAssignment } }, HttpStatusCode.Conflict);
            Check((await store.GetAsync(id))!.Plan.Maps.Length == 1, "Duplicate terrain changed the saved schedule.");
            detail = await Send(owner, HttpMethod.Put, adminPath + "/publication", new { published = true, expectedRevision = detail["revision"]!.GetValue<long>() });
            var publicDetail = await Send(first, HttpMethod.Get, publicPath);
            Check(!publicDetail.ToJsonString().Contains(mapId) && !publicDetail.ToJsonString().Contains("secret-map-name") && !publicDetail.ToJsonString().Contains("tiles"), "Public event exposed private map data.");
            var banner = new TournamentBanner(id, "Event banner", null);
            await Send(first, HttpMethod.Put, "/api/admin/tournaments/banner", banner, HttpStatusCode.Forbidden);
            await Send(owner, HttpMethod.Put, "/api/admin/tournaments/banner", banner);
            Check((await Send(first, HttpMethod.Get, "/api/tournaments/banner"))["banner"].Text("tournamentId") == id.ToString(), "Published banner was unavailable.");
            await Send(owner, HttpMethod.Delete, "/api/admin/tournaments/banner");
            Check((await Send(first, HttpMethod.Get, "/api/tournaments/banner"))["banner"] is null &&
                (await Send(first, HttpMethod.Get, publicPath))["tournament"].Text("id") == id.ToString(), "Hiding a banner hid its event.");
            var otherId = Guid.NewGuid();
            var other = await Send(owner, HttpMethod.Post, "/api/admin/tournaments", input with { Id = otherId, Name = "Second event" }, HttpStatusCode.Created);
            await Send(owner, HttpMethod.Put, $"/api/admin/tournaments/{otherId}/publication", new { published = true, expectedRevision = other["revision"]!.GetValue<long>() });
            await Send(owner, HttpMethod.Put, "/api/admin/tournaments/banner", new TournamentBanner(otherId, "Second banner", null));
            Check((await Send(second, HttpMethod.Get, "/api/tournaments/banner"))["banner"].Text("tournamentId") == otherId.ToString() &&
                (await Send(second, HttpMethod.Get, publicPath))["tournament"].Text("id") == id.ToString(), "Banner replacement invalidated an existing event link.");

            TournamentSubmitRequest Submission(JsonObject code) => new(Guid.NewGuid(), Guid.Parse(code.Text("id")), code.Int("revision"));
            var a = Submission(firstCode); var b = Submission(secondCode);
            await Send(second, HttpMethod.Post, publicPath + "/submissions", a, HttpStatusCode.NotFound);
            var beforeInitial = Directory.GetFiles(Path.Combine(settings.DataRoot, "tournament-sources")).Length;
            var initialRequests = new[] { a }.Concat(Enumerable.Range(0, 23).Select(_ => a with { RequestId = Guid.NewGuid() })).ToArray();
            // All requests intentionally race before there is a current submission.
            var receipts = await Task.WhenAll(initialRequests.Select(request => Send(first, HttpMethod.Post, publicPath + "/submissions", request))
                .Append(Send(second, HttpMethod.Post, publicPath + "/submissions", b)));
            var aReceipt = receipts[0]["submission"]!; var bReceipt = receipts[^1]["submission"]!;
            Check(receipts.Take(24).All(reply => JsonNode.DeepEquals(reply["submission"], aReceipt)) &&
                Directory.GetFiles(Path.Combine(settings.DataRoot, "tournament-sources")).Length == beforeInitial + 2 &&
                (await store.GetAsync(id))!.SubmissionReceipts.Count == 2,
                "Concurrent first submissions duplicated frozen sources or aggregate receipts.");
            Check(aReceipt["submissionOrder"]!.GetValue<long>() != bReceipt["submissionOrder"]!.GetValue<long>() && bReceipt.Text("language") == "csharp", "Concurrent submissions lost their receipt order or C# metadata.");
            var duplicate = a with { RequestId = Guid.NewGuid() };
            var frozenCount = Directory.GetFiles(Path.Combine(settings.DataRoot, "tournament-sources")).Length;
            var duplicates = await Task.WhenAll(Send(first, HttpMethod.Post, publicPath + "/submissions", duplicate),
                Send(first, HttpMethod.Post, publicPath + "/submissions", a with { RequestId = Guid.NewGuid() }));
            Check(duplicates.All(reply => JsonNode.DeepEquals(reply["submission"], aReceipt)) &&
                Directory.GetFiles(Path.Combine(settings.DataRoot, "tournament-sources")).Length == frozenCount,
                "Same-version submissions changed their receipt or copied the code again.");
            var beforeAliases = (await store.GetAsync(id))!.Revision;
            for (int i = 0; i < 200; ++i)
                await Send(first, HttpMethod.Post, publicPath + "/submissions", a with { RequestId = Guid.NewGuid() });
            Check((await store.GetAsync(id)) is { SubmissionReceipts.Count: 2 } unchanged && unchanged.Revision == beforeAliases,
                "Repeated request IDs enlarged the tournament aggregate.");
            var orderBeforeAlternating = (await store.GetAsync(id))!.LastSubmissionOrder;
            for (int i = 0; i < 200; ++i)
                await Send(first, HttpMethod.Post, publicPath + "/submissions", Submission(i % 2 == 0 ? replacementCode : firstCode));
            var compacted = (await store.GetAsync(id))!;
            Check(compacted.SubmissionReceipts.Count == 2 && compacted.LastSubmissionOrder == orderBeforeAlternating + 200 &&
                Directory.GetFiles(Path.Combine(settings.DataRoot, "tournament-sources")).Length == frozenCount + 1,
                "Alternating approved versions enlarged the aggregate or duplicated the source.");
            var replacement = Submission(replacementCode);
            var changed = (await Send(first, HttpMethod.Post, publicPath + "/submissions", replacement))["submission"]!;
            var old = (await Send(first, HttpMethod.Post, publicPath + "/submissions", a))["submission"]!;
            var alias = (await Send(first, HttpMethod.Post, publicPath + "/submissions", duplicate))["submission"]!;
            Check(JsonNode.DeepEquals(alias, old), "A retried alias after replacement changed the current submission.");
            Check(old.Text("id") == aReceipt.Text("id") && !old.Bool("current") && old["submissionOrder"]!.GetValue<long>() == aReceipt["submissionOrder"]!.GetValue<long>() &&
                changed["submissionOrder"]!.GetValue<long>() > aReceipt["submissionOrder"]!.GetValue<long>(), "Replayed submission changed the selected code or receipt order.");
            await Send(first, HttpMethod.Post, publicPath + $"/submissions/{changed.Text("id")}/confirm", new { });
            await Send(first, HttpMethod.Post, publicPath + "/submissions", Submission(firstCode), HttpStatusCode.Conflict);
            await Send(second, HttpMethod.Post, publicPath + $"/submissions/{changed.Text("id")}/confirm", new { }, HttpStatusCode.Conflict);
            Check((await Send(first, HttpMethod.Get, publicPath))["submission"].Bool("confirmed"), "Early confirmation did not lock the selected entry.");

            var namePath = adminPath + $"/maps/{mapId}/name";
            var rename = new { name = " secret-map-v2 ", expectedRevision = mapRevision };
            await Send(first, HttpMethod.Put, namePath, rename, HttpStatusCode.Forbidden);
            await Send(owner, HttpMethod.Put, namePath, rename with { name = " " }, HttpStatusCode.BadRequest);
            var renamed = await Send(owner, HttpMethod.Put, namePath, rename);
            Check(renamed["map"].Text("id") == mapId && renamed["map"].Text("name") == "secret-map-v2" &&
                renamed["map"].Int("draftRevision") == mapRevision + 1, "Renaming did not update the same private map draft.");
            await Send(owner, HttpMethod.Put, namePath, rename, HttpStatusCode.Conflict);
            var renamedMap = (await Send(owner, HttpMethod.Get, adminPath + $"/maps/{mapId}/draft"))["map"]!;
            Check(JsonNode.DeepEquals(renamedMap["tiles"], mapReply["map"]!["tiles"]) && JsonNode.DeepEquals(renamedMap["settings"], mapReply["map"]!["settings"]) &&
                (await store.GetAsync(id))!.Plan.Maps.Single().Map.Revision == mapRevision, "Renaming changed the terrain, settings, or the pinned assignment.");
            // Damage a different event in this isolated test store, then prove
            // reservation, polling, result adoption and registration close still work.
            var damagedPath = Path.Combine(settings.DataRoot, "tournaments", otherId.ToString("N") + ".json");
            await using var connection = postgres is null ? null : new NpgsqlConnection(Environment.GetEnvironmentVariable("COINHUNTER_TEST_POSTGRESQL"));
            string original;
            if (connection is null)
            {
                original = await File.ReadAllTextAsync(damagedPath);
                await File.WriteAllTextAsync(damagedPath, "{truncated");
            }
            else
            {
                await connection.OpenAsync();
                await using var read = new NpgsqlCommand("SELECT payload::text FROM coinhunter_operations.tournaments WHERE id=$1", connection);
                read.Parameters.AddWithValue(otherId);
                original = (string)(await read.ExecuteScalarAsync())!;
                await using var damage = new NpgsqlCommand("""
                    UPDATE coinhunter_operations.tournaments
                    SET payload=jsonb_set(payload,'{plan,submissionDeadline}','"invalid-date"'::jsonb)
                    WHERE id=$1
                    """, connection);
                damage.Parameters.AddWithValue(otherId);
                await damage.ExecuteNonQueryAsync();
            }
            try
            {
                Check((await store.ListAsync()).Any(state => state.Plan.Id == id) &&
                    !(await store.ListAsync()).Any(state => state.Plan.Id == otherId),
                    "A damaged tournament prevented listing an intact tournament.");
                var trial = new TournamentTestRequest(Guid.NewGuid(), Guid.Parse(ownCode.Text("id")), ownCode.Int("revision"), mapId, mapRevision, 4, 0, "pengko", false, false, 123);
                var trialReply = await Send(owner, HttpMethod.Post, adminPath + "/tests", trial, HttpStatusCode.Accepted);
                var executionId = Guid.Parse(trialReply.Text("executionId"));
                Check((await Send(owner, HttpMethod.Post, adminPath + "/tests", trial, HttpStatusCode.Accepted)).Text("executionId") == executionId.ToString(), "Test reservation retry duplicated the execution.");
                await Send(first, HttpMethod.Get, adminPath + $"/tests/{executionId}", expected: HttpStatusCode.Forbidden);
                await Send(first, HttpMethod.Get, adminPath + $"/tests/{executionId}/recording", expected: HttpStatusCode.Forbidden);
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
                    while (!(await store.GetAsync(id))!.Attempts.Any(t => t.ExecutionId == executionId && t.State == "test-finished" && t.FinalizationComplete))
                    { await coordinator.Reconcile(deadline.Token); await Task.Delay(150, deadline.Token); }
                var trialResult = await Send(owner, HttpMethod.Get, adminPath + $"/tests/{executionId}");
                Check(trialResult.Text("state") == "test-finished" && (await store.GetAsync(id))!.Decisions.Count == 0 &&
                    !(await Send(first, HttpMethod.Get, publicPath)).ToJsonString().Contains(executionId.ToString()), "A private trial affected or leaked into public event results.");
                var publicGames = await Send(first, HttpMethod.Get, publicPath + "/games?state=completed");
                Check(publicGames.Int("total") == 0 && (await Send(first, HttpMethod.Get, publicPath + "/bracket"))["rounds"]!.AsArray().Count == 0,
                    "Private trial or unconfirmed bracket was listed to a public viewer.");
                foreach (var suffix in new[] { "", "/events", "/replay" })
                    await Send(first, HttpMethod.Get, publicPath + $"/games/{executionId}" + suffix, expected: HttpStatusCode.NotFound);
                await Send(guest, HttpMethod.Get, publicPath + "/games?state=live", expected: HttpStatusCode.Unauthorized);
                Check((await gateway.Record(executionId, default))?.Registration.Request.Map.Revision == mapRevision,
                    "The trial did not retain the assigned map revision after a private draft edit.");
                using var recording = await owner.GetAsync(adminPath + $"/tests/{executionId}/recording");
                Check(recording.IsSuccessStatusCode && (await recording.Content.ReadAsStringAsync()).Contains("finished"), "Administrator could not retrieve the trial replay record.");
                var cancelId = Guid.Parse((await Send(owner, HttpMethod.Post, adminPath + "/tests",
                    trial with { RequestId = Guid.NewGuid() }, HttpStatusCode.Accepted)).Text("executionId"));
                await Send(first, HttpMethod.Delete, adminPath + $"/tests/{cancelId}", expected: HttpStatusCode.Forbidden);
                await Send(owner, HttpMethod.Delete, adminPath + $"/tests/{cancelId}", expected: HttpStatusCode.Accepted);
                await Send(owner, HttpMethod.Delete, adminPath + $"/tests/{cancelId}", expected: HttpStatusCode.Accepted);
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                    while (!(await store.GetAsync(id))!.Attempts.Any(t => t.ExecutionId == cancelId && t.State == "test-finished" && t.FinalizationComplete))
                    { await coordinator.Reconcile(deadline.Token); await Task.Delay(150, deadline.Token); }
                Check((await gateway.Record(cancelId, default))?.Result?.Result.Outcome == "aborted" &&
                    !(await Send(owner, HttpMethod.Get, adminPath + $"/tests/{cancelId}")).Bool("canCancel"),
                    "Cancelling a reserved private trial did not durably fence the original execution.");

                await store.ChangeAsync(id, s => { s.Plan = s.Plan with { SubmissionDeadline = DateTimeOffset.UtcNow.AddMilliseconds(200) }; return true; });
                using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    while ((await store.GetAsync(id))!.Event!.ClosedAt is null) { await coordinator.Reconcile(deadline.Token); await Task.Delay(100, deadline.Token); }
                await Send(second, HttpMethod.Post, publicPath + "/submissions", Submission(secondCode), HttpStatusCode.Conflict);
                var closed = await Send(second, HttpMethod.Get, publicPath);
                Check(closed["tournament"].Text("status") == "cancelled" && closed["submission"].Bool("confirmed") &&
                    (await store.GetAsync(id))!.ConfirmedEntries.Count == 2, "Deadline did not lock the final versions or apply the 8-player minimum.");
            }
            finally
            {
                if (connection is null) await File.WriteAllTextAsync(damagedPath, original);
                else
                {
                    await using var restore = new NpgsqlCommand("UPDATE coinhunter_operations.tournaments SET payload=$2::jsonb WHERE id=$1", connection);
                    restore.Parameters.AddWithValue(otherId);
                    restore.Parameters.AddWithValue(original);
                    await restore.ExecuteNonQueryAsync();
                }
            }
            Check((await store.ListAsync()).Any(state => state.Plan.Id == otherId), "A repaired tournament did not rejoin the store.");
            Check(GoogleAuthentication.IsDestination($"/events/{id}") && GoogleAuthentication.IsDestination($"/events/{id}/games/{Guid.NewGuid()}") &&
                !GoogleAuthentication.IsDestination($"/events/{id}/games/../admin") && GoogleAuthentication.IsDestination($"/admin/tournaments/{id}/maps/editor") &&
                !GoogleAuthentication.IsDestination("//example.com") && !GoogleAuthentication.IsDestination($"/events/{id}/../admin"), "OAuth return destination accepted an unsafe path or lost the event link.");
            var editor = $"/admin/tournaments/{id}/maps/editor";
            Check(GoogleAuthentication.IsDestination(editor + "?mapId=event-map-1") &&
                GoogleAuthentication.IsDestination("/admin/maps/editor?mapId=custom-map") &&
                !GoogleAuthentication.IsDestination(editor + "?mapId=map1&mapId=map2") &&
                !GoogleAuthentication.IsDestination(editor + "?mapId=../map1") &&
                !GoogleAuthentication.IsDestination($"/events/{id}?mapId=map1"), "OAuth return destination must preserve only a valid map selection on a map editor page.");
        }
        finally { await app.StopAsync(); }
        Console.WriteLine($"Tournament stage 3 {mode}: {checks} checks passed (HTTP authorization, concurrent submissions, frozen versions, private maps, banners and real trial replay).");
    }
}
