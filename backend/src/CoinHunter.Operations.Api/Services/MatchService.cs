using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace CoinHunter.Operations.Api.Services;

public sealed class MatchService(IAccountStore store, AccountService accounts, IMapStore maps, GameContent content, StorageSettings storage, ExecutionClient execution, AlgorithmValidationService validation, IConfiguration? configuration = null) : BackgroundService
{
    private readonly AlgorithmLanguages languagePolicy = new(configuration ?? new ConfigurationBuilder().Build());
    private readonly KeyedGate creation = new();
    private readonly KeyedGate applying = new();
    private readonly ConcurrentDictionary<(string Owner, Guid RequestKey), string> preparationStages = new();
    private FileSourceStore Exchange => new(storage.ExchangeRoot);
    private static string Owner(ExecutionScope scope) => scope.Kind + ":" + scope.SubjectId;
    internal static Guid HistorySourceKey(string id) =>
        new(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("coinhunter-match-history:" + id)).AsSpan(0, 16));
    public async Task<string> Create(ExecutionScope scope, JsonObject input, SourceReference? upload, string? idempotencyKey) =>
        (await CreateMatch(scope, input, upload, idempotencyKey, waitForStart: false)).Id;

    public Task<(string Id, JsonArray? Players)> Prepare(ExecutionScope scope, JsonObject input, SourceReference? upload, string? idempotencyKey, CancellationToken token = default) =>
        CreateMatch(scope, input, upload, idempotencyKey, waitForStart: true, token: token);

    public string? PreparationStage(ExecutionScope scope, Guid requestKey) =>
        preparationStages.GetValueOrDefault((Owner(scope), requestKey));

    private async Task<(string Id, JsonArray? Players)> CreateMatch(ExecutionScope scope, JsonObject input, SourceReference? upload, string? idempotencyKey, bool waitForStart, CancellationToken token = default)
    {
        var staged = new HashSet<Guid>(); if (upload is not null) staged.Add(upload.SourceKey);
        var committed = false;
        IDisposable? ownerLease = null;
        var owner = Owner(scope);
        Guid? progressKey = null;
        void ReportStage(string stage)
        {
            if (progressKey is Guid key) preparationStages[(owner, key)] = stage;
        }
        try
        {
            ownerLease = await creation.Enter(owner, token);
            token.ThrowIfCancellationRequested();
            var mode = input.Text("mode", "practice"); var dummy = input.Int("dummyCount", -1); var slot = input.Int("startSlot"); var character = input.Text("characterId", "pengko");
            var duel = mode != "practice";
            var publicDuel = mode == "public-duel";
            var workbenchTest = input.Bool("workbenchTest");
            if (mode is not ("practice" or "duel" or "public-duel") || dummy < 0 || dummy > (duel ? 2 : 3) || slot is < 0 or > 3 || !new[] { "pengko", "nyangtami", "dino", "lumi" }.Contains(character) || input["blackMatter"] is null || input["destroyWalls"] is null)
                throw new ServiceFault(400, "맵·봇·캐릭터·기믹 설정을 확인하세요.");
            if (workbenchTest && (duel || !waitForStart))
                throw new ServiceFault(400, "작업실 테스트는 연습 경기로 준비해야 합니다.");
            if (workbenchTest && scope.Kind != "user") throw new ServiceFault(401, "로그인이 필요합니다.");
            if (duel && scope.Kind != "user") throw new ServiceFault(publicDuel ? 401 : 400, "로그인이 필요합니다.");
            if ((mode == "duel") != input.ContainsKey("opponentHistoryId") ||
                publicDuel != input.ContainsKey("opponentRegistrationId") ||
                publicDuel != input.ContainsKey("opponentRegistrationVersion") ||
                mode == "duel" && string.IsNullOrWhiteSpace(input.Text("opponentHistoryId")) ||
                input.ContainsKey("opponentSource") || input.ContainsKey("opponentAlgorithmId"))
                throw new ServiceFault(400, "대결에 사용할 상대를 선택하세요.");
            var algorithmId = input["algorithmId"] is null ? null : input.Text("algorithmId");
            int? expectedRevision = input.ContainsKey("algorithmRevision") ? input.Int("algorithmRevision") : null;
            if (expectedRevision is <= 0 || expectedRevision is not null && algorithmId is null)
                throw new ServiceFault(400, "저장 알고리즘 ID와 1 이상의 리비전을 함께 지정하세요.");
            if (algorithmId is not null)
            {
                if (scope.Kind != "user") throw new ServiceFault(401, "로그인이 필요합니다.");
                if (upload is not null || input.ContainsKey("source")) throw new ServiceFault(400, "파일과 저장 알고리즘 중 하나만 선택하세요.");
            }
            else if (upload is null) throw new ServiceFault(400, "알고리즘 코드가 필요합니다.");

            var requestKey = Guid.NewGuid();
            if (idempotencyKey is not null && (!Guid.TryParseExact(idempotencyKey, "D", out requestKey) || requestKey == Guid.Empty))
                throw new ServiceFault(400, "Idempotency-Key는 UUID 형식이어야 합니다.");
            if (waitForStart && idempotencyKey is not null)
            {
                progressKey = requestKey;
                ReportStage("settings");
            }
            if (idempotencyKey is not null && await store.FindMatchRequest(owner, requestKey) is { } existing)
            {
                // A registered match owns its source snapshots even if the originals change.
                var registered = existing["request"]!.Deserialize<ExecutionRequest>(Protocol.JsonOptions)!;
                var hashes = registered.Participants.Select(player => player.Source.Sha256).ToArray();
                if (upload is not null) hashes[0] = upload.Sha256;
                var retryFingerprint = Fingerprint(input, hashes, registered.Participants.Select(player => player.Language).ToArray());
                if (existing.Text("fingerprint") != retryFingerprint || existing.Bool("waitForStart") != waitForStart)
                    throw new ServiceFault(409, "요청 ID의 내용이 이전과 다릅니다.");
                if (waitForStart)
                {
                    ReportStage("engine");
                    var prepared = await execution.Call(HttpMethod.Get, $"/internal/v1/matches/{existing.Text("id")}", token: token);
                    if (prepared.Text("state") != "prepared" || existing.Bool("startRequested") || existing.Text("stopReason").Length > 0)
                        throw new ServiceFault(409, "준비가 끝난 대기 중 경기만 다시 확인할 수 있습니다.");
                    return (existing.Text("id"), prepared["preparedPlayers"] as JsonArray);
                }
                return (existing.Text("id"), null);
            }

            var mapRevision = input["mapRevision"] is null ? (int?)null : input.Int("mapRevision");
            if (mapRevision is <= 0) throw new ServiceFault(400, "맵 버전을 확인하세요.");
            JsonObject map;
            try { map = await maps.Get(input.Text("mapId"), published: true); }
            catch (ServiceFault fault) when (mapRevision.HasValue && fault.Status == 404)
            {
                throw new ServiceFault(404, "선택한 맵이 게시 목록에서 제외되었습니다. 다른 맵을 선택하세요.", "match_map_changed");
            }
            if (mapRevision.HasValue && map.Int("revision") != mapRevision.Value)
                throw new ServiceFault(409, "게시된 맵이 변경되었습니다. 최신 맵을 선택하세요.", "match_map_changed");
            MapRules.Validate(map, content, true);
            SourceReference primary;
            MatchAlgorithmSource? savedSource = null;
            string language = input.Text("language", "javascript");
            if (algorithmId is not null)
            {
                var saved = await store.FindAlgorithm(scope.SubjectId.ToString(), algorithmId);
                savedSource = MatchAlgorithmSource.FromSaved(saved, expectedRevision);
                language = saved.Text("language", "javascript");
                if (input.ContainsKey("language") && input.Text("language") != language) throw new ServiceFault(400, "저장 알고리즘의 언어가 일치하지 않습니다.");
                languagePolicy.Require(language, true);
                primary = await accounts.Sources.Copy(savedSource.SourceKey, Exchange, language);
                staged.Add(primary.SourceKey);
            }
            else primary = upload ?? throw new ServiceFault(400, "알고리즘 코드가 필요합니다.");
            languagePolicy.Require(language, scope.Kind == "user");
            var sources = new List<SourceReference> { primary };
            var languages = new List<string> { language };
            AlgorithmPublication? opponent = null;
            if (mode == "duel")
            {
                var previous = await accounts.Algorithm(scope.SubjectId.ToString(), input.Text("opponentHistoryId"), true);
                var previousLanguage = previous.Text("language", "javascript");
                languagePolicy.Require(previousLanguage, true);
                var copied = await accounts.Sources.Copy(Guid.Parse(previous.Text("sourceKey")), Exchange, previousLanguage); staged.Add(copied.SourceKey); sources.Add(copied);
                languages.Add(previousLanguage);
            }
            else if (publicDuel)
            {
                if (!Guid.TryParseExact(input.Text("opponentRegistrationId"), "D", out var registrationId) ||
                    input.Int("opponentRegistrationVersion") < 1)
                    throw new ServiceFault(400, "대결에 사용할 등록 버전을 선택하세요.");
                opponent = await store.FindOpponent(scope.SubjectId.ToString(), registrationId.ToString(), input.Int("opponentRegistrationVersion"));
                languagePolicy.Require(opponent.Language, true);
                try
                {
                    var copied = await accounts.Sources.Copy(opponent.SourceKey, Exchange, opponent.Language);
                    staged.Add(copied.SourceKey);
                    if (!string.Equals(copied.Sha256, opponent.SourceHash, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Registered source integrity check failed.");
                    sources.Add(copied);
                    languages.Add(opponent.Language);
                }
                catch (IOException) { throw new ServiceFault(503, "등록한 상대 코드를 준비할 수 없습니다."); }
            }
            for (var i = 0; i < dummy; i++)
            {
                await using var example = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(content.Value.Text("example")));
                var copied = await Exchange.Put(example); staged.Add(copied.SourceKey); sources.Add(copied);
                languages.Add("javascript");
            }
            if ((await store.ActiveMatchIds(owner)).Length > 0)
                throw new ServiceFault(409, "진행 중인 게임을 먼저 종료하세요.");
            ReportStage("validation");
            // Revalidate immutable snapshots at server admission, including history opponents.
            // Client-supplied flags, old stored statuses and a successful save are not execution permission.
            await validation.RequirePassed(scope, primary, language, token);
            if (duel)
            {
                try { await validation.RequirePassed(scope, sources[1], languages[1], token, updateStored: !publicDuel); }
                catch (ServiceFault fault) when (publicDuel)
                {
                    throw new ServiceFault(fault.Status, "등록한 상대 코드가 현재 실행 검사를 통과하지 못했습니다.");
                }
            }
            ReportStage("engine");
            var id = Guid.NewGuid();
            var selectedSlots = duel ? new[] { slot, 3 - slot } : new[] { slot };
            var slots = selectedSlots.Concat(Enumerable.Range(0, 4).Except(selectedSlots)).ToArray();
            var request = new ExecutionRequest
            {
                ContractVersion = 1,
                RequestId = Guid.NewGuid(),
                MatchId = id,
                Scope = scope,
                Map = new MapSnapshot { Id = map.Text("id"), Revision = map.Int("revision"), Columns = map.Int("columns"), Rows = map.Int("rows"), Tiles = map["tiles"]!.AsArray().Select(value => value!.GetValue<int>()).ToArray(), Settings = JsonSerializer.SerializeToElement(map["settings"]) },
                Participants = sources.Select((source, index) => new ParticipantRequest { PlayerId = index, RunId = Guid.NewGuid(), Language = languages[index], Source = source, StartSlot = slots[index], CharacterId = index == 0 ? character : duel && index == 1 ? character == "pengko" ? "nyangtami" : "pengko" : "kobi" }).ToArray(),
                Options = new MatchOptions { Mode = mode, OpponentName = opponent?.Name, BlackMatter = input.Bool("blackMatter"), DestroyWalls = input.Bool("destroyWalls") }
            };
            var match = new JsonObject
            {
                ["id"] = id.ToString(), ["owner"] = owner, ["scope"] = JsonSerializer.SerializeToNode(scope, Protocol.JsonOptions),
                ["requestKey"] = requestKey.ToString(), ["fingerprint"] = Fingerprint(input, sources.Select(source => source.Sha256), languages),
                ["request"] = JsonSerializer.SerializeToNode(request, Protocol.JsonOptions),
                ["mapName"] = map.Text("name"), ["createdAt"] = DateTimeOffset.UtcNow.ToString("O"), ["completed"] = false, ["applied"] = false
            };
            if (waitForStart) match["waitForStart"] = true;
            if (workbenchTest) match["workbenchTest"] = true;
            // Register against the selected revision under the same writer lock as saves and deletions.
            token.ThrowIfCancellationRequested();
            await store.RegisterMatch(match, scope.Kind == "user" ? scope.SubjectId.ToString() : null, savedSource, opponent);
            committed = true;
            try
            {
                token.ThrowIfCancellationRequested();
                var view = await PrepareExecution(request, token);
                token.ThrowIfCancellationRequested();
                if (waitForStart)
                {
                    if (view.Text("state") != "prepared") throw new ServiceFault(409, "경기 준비가 끝나지 않았습니다.");
                    return (id.ToString(), view["preparedPlayers"] as JsonArray);
                }
                else if (view.Text("state") == "prepared") await SendStart(id);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await Stop(id.ToString(), scope);
                throw;
            }
            catch (ServiceFault fault) when (fault.Code == Protocol.AdmissionRejectedCode)
            {
                // Only a confirmed pre-registration rejection can roll back. An
                // unavailable service/lost response may already own a running game.
                await store.Change(data => { var list = JsonData.Array(data, "matches"); list.Remove(JsonData.Find(data, "matches", id.ToString())); return Task.FromResult(true); }, "matches");
                committed = false; throw;
            }
            return (id.ToString(), null);
        }
        catch (ServiceFault fault) when (fault.Code == ServiceFault.StorageCommitUncertain)
        {
            committed = true;
            throw;
        }
        finally
        {
            try { if (!committed) foreach (var key in staged) await Exchange.Delete(key); }
            finally
            {
                if (progressKey is Guid key) preparationStages.TryRemove((owner, key), out _);
                ownerLease?.Dispose();
            }
        }
    }
    private static string Fingerprint(JsonObject input, IEnumerable<string> hashes, IReadOnlyList<string> languages)
    {
        var options = input.CloneObject();
        options.Remove("source");
        var languageKey = languages.Any(value => value != "javascript") ? "/languages:" + string.Join(',', languages) : "";
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            Canonical(options)!.ToJsonString() + string.Join(',', hashes) + languageKey)));
    }

    private async Task<JsonObject> PrepareExecution(ExecutionRequest request, CancellationToken token)
    {
        var view = await execution.Call(HttpMethod.Post, "/internal/v1/matches", request, token, candidateValidation: request.Participants.Any(player => player.Language == "csharp"));
        for (var attempt = 0; view.Text("state") == "accepted" && attempt < 200; attempt++)
        {
            await Task.Delay(100, token);
            view = await execution.Call(HttpMethod.Get, $"/internal/v1/matches/{request.MatchId}", token: token);
        }
        if (view.Text("state") == "accepted") throw new ServiceFault(503, "게임 준비가 지연되고 있습니다. 같은 요청 ID로 다시 확인하세요.");
        if (view.Text("state") == "failed" || view["result"] is JsonObject result && result["snapshot"] is null) throw new ServiceFault(400, "알고리즘을 실행하지 못했습니다. 코드 검사를 실행하세요.");
        return view;
    }
    public async Task CancelPreparation(ExecutionScope scope, Guid requestKey)
    {
        var owner = Owner(scope);
        // Wait for any preparation already in progress for this owner to settle.
        using var lease = await creation.Enter(owner);
        // Also handles a 201 that the server sent before the browser could read it.
        var match = await store.FindMatchRequest(owner, requestKey);
        if (match is not null && match.Bool("waitForStart") && !match.Bool("startRequested") && !match.Bool("completed"))
            await Stop(match.Text("id"), scope);
    }
    private Task<JsonObject> SendStart(Guid matchId) =>
        execution.Call(HttpMethod.Post, $"/internal/v1/matches/{matchId}/start", new StartPayload(Guid.NewGuid()));
    public async Task StartPrepared(string id, ExecutionScope scope)
    {
        var match = await Owned(id, scope);
        if (!match.Bool("waitForStart")) throw new ServiceFault(409, "준비 단계에서 만든 경기만 시작할 수 있습니다.");
        var view = await execution.Call(HttpMethod.Get, $"/internal/v1/matches/{id}");
        if (view.Text("state") == "running" && match.Bool("startRequested")) return;
        if (view.Text("state") != "prepared") throw new ServiceFault(409, "준비 대기 시간이 지났거나 종료된 경기입니다. 다시 준비하세요.");
        await store.Change(data =>
        {
            var item = JsonData.Find(data, "matches", id);
            if (item.Bool("completed") || item.Text("stopReason").Length > 0 ||
                scope.Kind == "user" && !JsonData.Array(data, "users").OfType<JsonObject>().Any(user => user.Text("id") == scope.SubjectId.ToString() && user.Bool("active")))
                throw new ServiceFault(409, "이미 종료됐거나 시작할 수 없는 경기입니다.");
            item["startRequested"] = true;
            return Task.FromResult(true);
        }, "users", "matches");
        await SendStart(Guid.Parse(id));
    }
    private static JsonNode? Canonical(JsonNode? value) => value switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, Canonical(pair.Value)))),
        JsonArray array => new JsonArray(array.Select(Canonical).ToArray()),
        _ => value?.DeepClone()
    };
    public async Task<JsonObject> Owned(string id, ExecutionScope scope)
    {
        var item = await store.FindMatch(id, Owner(scope));
        return item ?? throw new ServiceFault(404, "게임을 찾을 수 없습니다.");
    }
    public async Task<JsonObject> View(string id, ExecutionScope scope, int? afterSequence = null, CancellationToken token = default)
    {
        var item = await Owned(id, scope);
        if (item["finalSnapshot"] is JsonObject final) return final;
        var view = await execution.Call(HttpMethod.Get, $"/internal/v1/matches/{Guid.Parse(id)}" + (afterSequence.HasValue ? $"?afterSequence={afterSequence.Value}" : ""), token: token, waitForSnapshot: afterSequence.HasValue);
        if (view["result"] is JsonObject)
        {
            await Apply(item, view);
            var finalSnapshot = (await Owned(id, scope))["finalSnapshot"]?.CloneObject();
            if (finalSnapshot is not null) return finalSnapshot;
        }
        return view["snapshot"]?.CloneObject() ?? throw new ServiceFault(409, "게임을 준비 중입니다.");
    }
    public async Task Stop(string id, ExecutionScope scope, string reason = "user-stopped")
    {
        var item = await Owned(id, scope);
        await store.SetMatchStopReason(id, reason);
        if (!item.Bool("completed"))
        {
            var request = item["request"]!.Deserialize<ExecutionRequest>(Protocol.JsonOptions)!;
            await execution.Call(HttpMethod.Post, $"/internal/v1/matches/{Guid.Parse(id)}/stop", new ExecutionStop(Guid.NewGuid(), reason, request));
            var view = await execution.Call(HttpMethod.Get, $"/internal/v1/matches/{Guid.Parse(id)}"); await Apply(item, view);
        }
    }
    public async Task StopOwner(string userId)
    {
        var scope = new ExecutionScope { Kind = "user", SubjectId = Guid.Parse(userId) };
        var ids = await store.ActiveMatchIds(Owner(scope));
        foreach (var id in ids) await Stop(id, scope, "account-ended");
    }
    private async Task Apply(JsonObject item, JsonObject view)
    {
        if (view["result"] is not JsonObject result) return;
        if(view["resultFinalized"] is null)throw new ServiceFault(503,"실행 서비스의 결과 확정 계약이 일치하지 않습니다. 운영·실행 서비스를 함께 업데이트하세요.");
        if(!view["resultFinalized"]!.GetValue<bool>())return;
        using (await applying.Enter(item.Text("id")))
        {
            item = await store.FindMatch(item.Text("id")) ?? throw new ServiceFault(404, "게임을 찾을 수 없습니다.");
            var id = item.Text("id"); var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(result.ToJsonString())));
            var snapshot = (result["snapshot"] as JsonObject ?? view["snapshot"] as JsonObject)?.CloneObject();
            var reason = result.Text("reason");
            if (string.IsNullOrEmpty(reason)) reason = snapshot?["game"]?.Text("reason", "runtime-failure") ?? "runtime-failure";
            if (snapshot?["game"] is JsonObject game && (game.Text("status") != "finished" || game.Text("reason") != reason))
            {
                game["status"] = "finished"; game["reason"] = reason; snapshot["sequence"] = snapshot.Int("sequence") + 1;
            }
            var scope = item["scope"]!.Deserialize<ExecutionScope>(Protocol.JsonOptions)!;
            // Reuse the immutable snapshot even when a previous metadata commit failed or its response was lost.
            JsonObject? history = null;
            if (!item.Bool("workbenchTest") && !item.Bool("applied") &&
                (!item.Bool("waitForStart") || item.Bool("startRequested")) && scope.Kind == "user" &&
                !new[] { "prepare-expired", "server-shutdown", "account-ended", "runtime-failure", "execution-host-restarted", "recording-failure", "resource-memory-limit", "resource-cleanup-unconfirmed" }.Contains(reason) &&
                snapshot?["game"]?["players"]?[0] is JsonObject player)
            {
                var request = item["request"]!.Deserialize<ExecutionRequest>(Protocol.JsonOptions)!;
                var primary = request.Participants[0];
                var owner = scope.SubjectId.ToString();
                var historySource = await accounts.Sources.EnsureSnapshot(HistorySourceKey(id), primary.Source,
                    () => Exchange.Open(primary.Source.SourceKey, primary.Language), primary.Language,
                    async () => await store.FindMatch(id, Owner(scope)) is { } pending &&
                        !pending.Bool("applied") && !pending.Bool("completed") &&
                        await store.FindAlgorithm(owner, id, history: true) is null);
                history = new JsonObject
                {
                    ["id"] = id, ["matchId"] = id, ["ownerId"] = owner, ["playedAt"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["mapId"] = request.Map.Id, ["mapName"] = item.Text("mapName"), ["algorithmName"] = player.Text("name"),
                    ["characterId"] = player.Text("characterId"), ["score"] = player.Int("score"), ["reason"] = reason,
                    ["mode"] = request.Options.Mode, ["sourceKey"] = historySource.SourceKey.ToString(), ["language"] = primary.Language,
                    ["sourceHash"] = primary.Source.Sha256
                };
                var isDuel = request.Options.Mode != "practice";
                history["botCount"] = request.Participants.Length - (isDuel ? 2 : 1);
                if (isDuel && snapshot["game"]?["players"]?[1] is JsonObject opponent)
                {
                    var opponentScore = opponent.Int("score");
                    history["opponentName"] = opponent.Text("name");
                    history["opponentScore"] = opponentScore;
                    if (reason == "coins-collected")
                        history["duelOutcome"] = player.Int("score") == opponentScore ? "draw" :
                            player.Int("score") > opponentScore ? "win" : "loss";
                }
            }
            await store.FinalizeMatch(new(id, hash, snapshot, result["recording"], history));
            await Acknowledge(item);
        }
    }
    private async Task Acknowledge(JsonObject match)
    {
        var id = match.Text("id");
        await execution.Call(HttpMethod.Post, $"/internal/v1/results/{id}/ack", new ResultAcknowledgement(Guid.Parse(id), 1));
        // Finalization has committed the history snapshot. Keep the receipt pending if
        // file removal fails so reconciliation can retry without reading the original code.
        var request = match["request"]!.Deserialize<ExecutionRequest>(Protocol.JsonOptions)!;
        try
        {
            var exchange = Exchange;
            if (Directory.Exists(exchange.Root))
                foreach (var participant in request.Participants)
                    await exchange.Delete(participant.Source.SourceKey);
        }
        catch (UnauthorizedAccessException error) { throw new IOException("Match source cleanup must be retried.", error); }
        await store.MarkMatchAcknowledged(id);
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Refresh(); }
            catch (Exception error) when (error is ServiceFault or HttpRequestException or OperationCanceledException or IOException) { }
            try { await Task.Delay(500, stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
    public Task RefreshHistory(ExecutionScope scope) => Refresh(Owner(scope));

    public async Task Refresh(string? owner = null)
    {
        var pending = await store.PendingMatches(owner);
        foreach (var item in pending)
        {
            var itemOwner = item.Text("owner");
            using var lease = await creation.Enter(itemOwner, skipBusy: true);
            if (lease is null) continue;
            try
            {
                var current = await store.FindMatch(item.Text("id"), itemOwner);
                if (current is not null && (!current.Bool("completed") || !current.Bool("acknowledged")))
                    await Reconcile(current);
            }
            catch (Exception error) when (error is ServiceFault or HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException)
            { /* Retain this receipt for retry; one game must not starve later owners. */ }
        }
    }
    private async Task Reconcile(JsonObject item)
    {
        // Applied summaries must never be recreated as games when an execution record is unavailable.
        if (item.Bool("completed"))
        {
            await Acknowledge(item);
            return;
        }
        var request = item["request"]!.Deserialize<ExecutionRequest>(Protocol.JsonOptions)!;
        var ended = item.Text("stopReason");
        if (request.Scope.Kind == "user" && await accounts.User(request.Scope.SubjectId.ToString()) is null) ended = "account-ended";
        JsonObject? view = null;
        try { view = await execution.Call(HttpMethod.Get, $"/internal/v1/matches/{request.MatchId}"); }
        catch (ServiceFault fault) when (fault.Status == 404) { }
        if (view is null && ended.Length == 0)
        {
            if (item.Bool("waitForStart") || request.Participants.Any(player => player.Language == "csharp") && !languagePolicy.CSharpEnabled) ended = "prepare-failed";
            else
            {
                try { view = await execution.Call(HttpMethod.Post, "/internal/v1/matches", request, candidateValidation: request.Participants.Any(player => player.Language == "csharp")); }
                catch (ServiceFault fault) when (fault.Code == Protocol.AdmissionRejectedCode) { ended = "prepare-failed"; }
            }
        }
        if (view?["result"] is JsonObject) { await Apply(item, view); return; }
        if (ended.Length > 0)
        {
            await execution.Call(HttpMethod.Post, $"/internal/v1/matches/{request.MatchId}/stop", new ExecutionStop(Guid.NewGuid(), ended, request));
            view = await execution.Call(HttpMethod.Get, $"/internal/v1/matches/{request.MatchId}");
            await Apply(item, view);
        }
        else if (view?.Text("state") == "prepared" && (!item.Bool("waitForStart") || item.Bool("startRequested"))) await SendStart(request.MatchId);
    }
}
