namespace CoinHunter.Contracts;

public sealed record ApiRouteContract(
    string Method, string Path, string Access, int RequiredStage, string Input, string Output);

public static class ApiCatalog
{
    public static readonly ApiRouteContract[] Public =
    [
        new("GET", "/api/languages", "public", 5, "none", "effective language capabilities; C# beta disabled by default"),
        new("GET", "/api/session", "public", 3, "none", "{user,mock,google,identities}"),
        new("GET", "/api/auth/google/start", "public", 3, "query: next", "302 + flow cookie"),
        new("GET", "/api/auth/google/callback", "oauth-flow", 3, "query: code,state,error", "302 + session cookie"),
        new("POST", "/api/auth/mock", "development", 3, "JSON: email", "{user}"),
        new("POST", "/api/auth/logout", "session", 3, "none", "{ok}"),
        new("GET", "/api/admin/users", "admin", 3, "none", "{users}"),
        new("PUT", "/api/admin/users/{id}", "admin", 3, "JSON: active,role,expectedActive,expectedRole", "user"),
        new("GET", "/api/algorithm-assistant/contract", "user", 5, "language (default javascript); enabled language required", "language-specific versioned authoring rules, limits and starter"),
        new("GET", "/api/algorithms", "user", 5, "none", "{algorithms}"),
        new("POST", "/api/algorithms", "user", 150, "text/plain + query:name,language(default javascript); legacy JSON", "201 validated algorithm metadata or 400 diagnostic"),
        new("POST", "/api/algorithms/validate", "user", 5, "text/plain + query:language; legacy JSON:source,language", "200/400 diagnostic; current language policy required"),
        new("GET", "/api/algorithms/{id}", "owner", 5, "query:metadata=1", "metadata; legacy small JSON source"),
        new("PUT", "/api/algorithms/{id}", "owner", 150, "text/plain + query:name,revision,language(original default); legacy JSON", "validated metadata, 400 diagnostic, or 409 revision/language conflict"),
        new("DELETE", "/api/algorithms/{id}", "owner", 5, "query: revision (positive integer)", "200 {ok} for a soft delete or retry; 404 missing or not owned; 409 stale revision"),
        new("GET", "/api/algorithms/{id}/source", "owner", 5, "none", "text/plain + X-Coinhunter-Metadata"),
        new("POST", "/api/algorithms/{id}/validate", "owner", 40, "none", "saved-source validation queue status"),
        new("GET", "/api/history", "user", 5, "none", "{history}; primary language/hash, old records default javascript"),
        new("GET", "/api/algorithm-opponents", "user", 5, "none", "{opponents}; registered version, display name, nickname and language"),
        new("PUT", "/api/algorithms/{id}/publication", "owner", 5, "expectedPublicationId query (empty for first registration) and {revision}", "{publication}"),
        new("DELETE", "/api/algorithms/{id}/publication", "owner", 5, "expectedPublicationId query", "{publication:null}"),
        new("GET", "/api/maps", "public", 5, "none", "{maps}"),
        new("GET", "/api/example", "public; csharp user-beta", 5, "query:language(default javascript)", "language-specific text/plain attachment"),
        new("GET", "/api/admin/maps/default-settings", "admin", 5, "none", "{settings,limits}"),
        new("POST", "/api/admin/maps/validate-array", "admin", 5, "JSON: source,columns,rows", "{map}"),
        new("POST", "/api/admin/maps/validate-json", "admin", 5, "map JSON", "{map}"),
        new("PUT", "/api/admin/maps/order", "admin", 5, "JSON: ids,expectedIds", "{ok}"),
        new("GET", "/api/admin/maps", "admin", 5, "query:includeSamples=1", "{maps}"),
        new("POST", "/api/admin/maps", "admin", 5, "draft JSON", "201 {map,state}"),
        new("POST", "/api/admin/maps/{id}/copy", "admin", 5, "JSON: name,sourceRevision", "201 {map,state}"),
        new("GET", "/api/admin/maps/{id}/settings", "admin", 5, "none", "{map,state,limits}"),
        new("PUT", "/api/admin/maps/{id}/settings", "admin", 5, "JSON: settings,expectedRevision", "{map,state,limits}"),
        new("GET", "/api/admin/maps/{id}/preview", "admin", 5, "query:revision", "{map}"),
        new("POST", "/api/admin/maps/{id}/publish", "admin", 5, "JSON: revision,expected", "{state}"),
        new("PUT", "/api/admin/maps/{id}/visibility", "admin", 5, "JSON: enabled,expected", "{state}"),
        new("GET", "/api/admin/maps/{id}/draft", "admin", 5, "none", "{map,state}"),
        new("PUT", "/api/admin/maps/{id}/draft", "admin", 5, "draft JSON + expectedRevision", "{map,state}"),
        new("POST", "/api/game/validate", "guest-or-user", 6, "text/plain + query:language; C# requires user-beta", "200/400 diagnostic"),
        new("POST", "/api/matches", "guest-or-user", 6, "text/plain + X-Coinhunter-Options:language or JSON with algorithmId and optional algorithmRevision for saved code; history language resolved by server", "201 {id}"),
        new("POST", "/api/matches/prepare", "guest-or-user", 6, "same input as POST /api/matches; optional expected published mapRevision; optional Idempotency-Key for progress lookup; workbenchTest=true for a signed-in practice match without user history", "201 {id,state:prepared,players}"),
        new("GET", "/api/matches/prepare/{requestKey}", "preparation-owner", 6, "Idempotency-Key from prepare request", "{stage: settings | validation | engine | null}"),
        new("POST", "/api/matches/{id}/start", "match-owner", 6, "prepared match", "{ok}"),
        new("GET", "/api/matches/{id}", "match-owner", 6, "none", "{sequence,game,logs}"),
        new("GET", "/api/matches/{id}/events", "match-owner", 6, "SSE subscription", "event:snapshot; data:{sequence,game,logs}"),
        new("DELETE", "/api/matches/{id}", "match-owner", 6, "none", "{ok}"),
        new("GET", "/api/matches/{id}/recording", "match-owner", 7, "closed match", "application/x-ndjson stream"),
        new("GET", "/api/tournaments", "user", 9, "none", "published event summaries"),
        new("GET", "/api/tournaments/banner", "user", 9, "none", "published home banner"),
        new("GET", "/api/tournaments/{id}", "user", 9, "none", "event summary and own submission"),
        new("GET", "/api/tournaments/{id}/bracket", "user", 9, "published event", "public bracket, scores and advancement"),
        new("GET", "/api/tournaments/{id}/qualification", "user", 9, "page", "public qualification standings"),
        new("GET", "/api/tournaments/{id}/games", "user", 9, "state=live|completed,page", "official game summaries"),
        new("GET", "/api/tournaments/{id}/games/{executionId}", "user", 9, "published official game", "public participant and result summary"),
        new("GET", "/api/tournaments/{id}/games/{executionId}/events", "user", 9, "official game subscription", "sanitized board snapshot SSE"),
        new("GET", "/api/tournaments/{id}/games/{executionId}/replay", "user", 9, "offset or atMs", "bounded verified replay frames"),
        new("POST", "/api/tournaments/{id}/submissions", "user", 9, "requestId,algorithmId,revision", "immutable submission receipt"),
        new("POST", "/api/tournaments/{id}/submissions/{submissionId}/confirm", "user", 9, "own submission", "locked submission"),
        new("GET", "/api/admin/tournaments", "admin", 9, "none", "event list and home banner"),
        new("POST", "/api/admin/tournaments", "admin", 9, "event settings", "created draft event"),
        new("GET", "/api/admin/tournaments/{id}", "admin", 9, "none", "event setup, private maps, assignments, entries and trials"),
        new("GET", "/api/admin/tournaments/{id}/operations", "admin", 9, "section=attempts|history,state,page", "official execution queue, recovery audit and result history"),
        new("POST", "/api/admin/tournaments/{id}/operations/recheck", "admin", 9, "executionId,requestId", "idempotent termination recheck of the original execution"),
        new("POST", "/api/admin/tournaments/{id}/operations/resolve-review", "admin", 9, "requestId,expectedRevision,action,reason", "audited official result review decision"),
        new("PUT", "/api/admin/tournaments/{id}/settings", "admin", 9, "settings and expectedRevision", "event setup"),
        new("PUT", "/api/admin/tournaments/{id}/publication", "admin", 9, "published,expectedRevision", "event setup"),
        new("PUT", "/api/admin/tournaments/banner", "admin", 9, "tournamentId,title,imageData", "home banner"),
        new("DELETE", "/api/admin/tournaments/banner", "admin", 9, "none", "{ok}"),
        new("GET", "/api/admin/tournaments/{id}/maps", "admin", 9, "none", "private map list"),
        new("POST", "/api/admin/tournaments/{id}/maps", "admin", 9, "map draft", "{map,state}"),
        new("GET", "/api/admin/tournaments/{id}/maps/{mapId}/draft", "admin", 9, "none", "{map,state}"),
        new("PUT", "/api/admin/tournaments/{id}/maps/{mapId}/draft", "admin", 9, "map draft and expectedRevision", "{map,state}"),
        new("PUT", "/api/admin/tournaments/{id}/maps/{mapId}/name", "admin", 9, "name and expectedRevision", "map summary and event revisions"),
        new("PUT", "/api/admin/tournaments/{id}/schedule", "admin", 9, "assignments and expectedRevision", "event setup"),
        new("POST", "/api/admin/tournaments/{id}/tests", "admin", 9, "immutable private map and own validated code", "202 {executionId}"),
        new("GET", "/api/admin/tournaments/{id}/tests/{executionId}", "admin", 9, "none", "private trial status and game snapshot"),
        new("DELETE", "/api/admin/tournaments/{id}/tests/{executionId}", "admin", 9, "none", "202 idempotent private trial cancellation"),
        new("GET", "/api/admin/tournaments/{id}/tests/{executionId}/recording", "admin", 9, "completed trial", "application/x-ndjson stream")
    ];

    public static readonly ApiRouteContract[] Internal =
    [
        new("GET", "/internal/v1/languages", "service", 4, "none", "execution language capabilities"),
        new("GET", "/internal/v1/resources", "service", 4, "none", "OS adapter and reserved memory/process budget"),
        new("POST", "/internal/v1/matches", "service", 4, "ExecutionRequest + idempotent requestId; existing identities survive policy disablement", "202 ExecutionAccepted; pre-registration rejection code execution_admission_rejected"),
        new("POST", "/internal/v1/candidates/matches", "service", 4, "development opt-in + owner scope + C# participant; no browser capability", "202 private candidate execution"),
        new("GET", "/internal/v1/candidates/csharp/readiness", "service", 4, "none", "candidate policy and explicit pending public acceptance gates"),
        new("POST", "/internal/v1/candidates/csharp/cache/maintenance", "service", 4, "explicit dryRun boolean; server retention policy", "derived artifact cache trim report; active leases retained"),
        new("GET", "/internal/v1/matches/{id}", "service", 4, "optional afterSequence; update wait <= 1s", "execution state + latest snapshot"),
        new("POST", "/internal/v1/matches/{id}/start", "service", 4, "requestId", "ack; requires prepared"),
        new("POST", "/internal/v1/matches/{id}/stop", "service", 4, "ExecutionStop; optional immutable execution request binds cancellation before admission", "ack; durable cancellation prevents late admission"),
        new("GET", "/internal/v1/matches/{id}/events", "service", 6, "SSE subscription", "versioned execution stream"),
        new("POST", "/internal/v1/validations", "service", 4, "source reference + scope + requestId + language (default javascript; csharp candidate opt-in)", "preflight result; C# evidence never grants gameplay"),
        new("POST", "/internal/v1/results/{id}/ack", "service", 6, "ResultAcknowledgement", "ack; idempotent"),
        new("GET", "/internal/v1/matches/{id}/recording", "service", 7, "closed match", "application/x-ndjson stream"),
        new("GET", "/internal/v1/game-records", "service", 7, "state,offset,limit", "private execution summaries and ingestion status"),
        new("GET", "/internal/v1/game-records/notifications", "service", 7, "limit,tournamentOnly", "undelivered verified result notifications"),
        new("GET", "/internal/v1/game-records/{id}", "service", 7, "execution id", "private recording header and ingestion status"),
        new("GET", "/internal/v1/game-records/{id}/calls", "service", 7, "playerId,afterCall,limit or callId", "private MoveNext call observations"),
        new("GET", "/internal/v1/game-records/{id}/turns", "service", 7, "playerId,afterTurn,limit", "private turn observations"),
        new("GET", "/internal/v1/game-records/{id}/results", "service", 7, "optional version (latest by default)", "immutable result, verification, ingestion status and notification id"),
        new("GET", "/internal/v1/game-records/{id}/replay", "service", 9, "official result version, offset or atMs", "bounded sanitized replay frames"),
        new("POST", "/internal/v1/game-records/notifications/ack", "service", 7, "GameResultNotification", "idempotent delivery acknowledgement")
    ];

    public static ApiRouteContract? Find(IEnumerable<ApiRouteContract> routes, string method, string path)
    {
        var parts = path.Split('/');
        return routes.FirstOrDefault(route => route.Method == method &&
            route.Path.Split('/') is var expected && expected.Length == parts.Length &&
            expected.Zip(parts).All(pair => pair.First == "{id}" ? pair.Second.Length > 0 : pair.First == pair.Second));
    }
}
