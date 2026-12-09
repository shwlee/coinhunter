using System.Text.Json.Nodes;
using CoinHunter.Contracts;

namespace CoinHunter.Infrastructure.Storage;

public sealed class ServiceFault(int status, string message, string code = "request_failed") : Exception(message)
{
    public const string StorageCommitUncertain = "storage_commit_uncertain";
    public int Status { get; } = status;
    public string Code { get; } = code;
}

public interface IAccountStore
{
    Task<T> Read<T>(Func<JsonObject, T> read);
    Task<T> Change<T>(Func<JsonObject, Task<T>> change);
    Task<T> Read<T>(Func<JsonObject, T> read, params string[] collections) => Read(read);
    Task<T> Change<T>(Func<JsonObject, Task<T>> change, params string[] collections) => Change(change);

    Task<JsonObject?> FindActiveUser(string id) => Read(data => OperationsRecords.Find(data, "users", id, user => user.Bool("active")), "users");
    Task<JsonObject?> FindAlgorithm(string owner, string id, bool history = false)
    {
        var collection = history ? "history" : "algorithms";
        return Read(data => OperationsRecords.Find(data, collection, id,
            item => item.Text("ownerId") == owner && (history || OperationsRecords.IsActiveAlgorithm(item))), collection);
    }
    Task<OperationsList> ListAlgorithms(string owner, OperationsPage? page = null) => Read(data =>
        OperationsRecords.Page(OperationsRecords.Rows(data, "algorithms")
            .Where(item => item.Text("ownerId") == owner && OperationsRecords.IsActiveAlgorithm(item)), page), "algorithms");
    Task<HistoryList> ListHistory(string owner, HistoryPage? page = null) => Read(data =>
        OperationsRecords.HistoryPage(OperationsRecords.Rows(data, "history").Where(item => item.Text("ownerId") == owner), page), "history");
    Task<JsonObject[]> ListOpponents(string owner) => Read(data =>
    {
        var authors = OperationsRecords.Rows(data, "users")
            .Where(user => user.Bool("active") && user.Text("id") != owner)
            .ToDictionary(user => user.Text("id"), user => user.Text("nickname", "플레이어"));
        var opponents = new List<JsonObject>();
        foreach (var algorithm in OperationsRecords.Rows(data, "algorithms"))
        {
            if (!authors.TryGetValue(algorithm.Text("ownerId"), out var nickname) ||
                AlgorithmPublication.From(algorithm) is not { } publication) continue;
            var item = publication.Metadata();
            item["nickname"] = nickname;
            opponents.Add(item);
        }
        return opponents.ToArray();
    }, "users", "algorithms");
    Task<AlgorithmPublication> FindOpponent(string owner, string id, int revision) => Read(data =>
        RequireOpponent(data, owner, id, revision), "users", "algorithms");
    Task<JsonObject?> SetPublication(string owner, string id, int? revision) => Change(data =>
    {
        RequireActiveWriter(data, owner);
        var item = OperationsRecords.Rows(data, "algorithms").SingleOrDefault(row =>
            row.Text("id") == id && row.Text("ownerId") == owner && OperationsRecords.IsActiveAlgorithm(row))
            ?? throw new ServiceFault(404, "알고리즘을 찾을 수 없습니다.");
        if (revision.HasValue) return Task.FromResult<JsonObject?>(AlgorithmPublication.Set(item, revision.Value));
        item.Remove("publication");
        return Task.FromResult<JsonObject?>(null);
    }, "users", "algorithms");

    private static AlgorithmPublication RequireOpponent(JsonObject data, string owner, string id, int revision)
    {
        var algorithm = OperationsRecords.Rows(data, "algorithms").SingleOrDefault(row =>
            row["publication"].Text("id") == id && row.Text("ownerId") != owner);
        var publication = AlgorithmPublication.From(algorithm);
        if (publication is null || publication.Revision != revision ||
            !OperationsRecords.Rows(data, "users").Any(user =>
                user.Text("id") == algorithm.Text("ownerId") && user.Bool("active")))
            throw AlgorithmPublication.Unavailable();
        return publication;
    }
    Task<JsonObject> SaveAlgorithm(AlgorithmWrite write) => Change(data =>
    {
        RequireActiveWriter(data, write.Owner);
        var current = write.Id is null ? null : OperationsRecords.Rows(data, "algorithms").SingleOrDefault(item => item.Text("id") == write.Id);
        var updated = OperationsRecords.ApplyAlgorithmWrite(current, write);
        if (current is null) JsonData.Array(data, "algorithms").Add(updated);
        return Task.FromResult(updated.CloneObject());
    }, "users", "algorithms");
    Task SoftDeleteAlgorithm(string owner, string id, int expectedRevision) => Change(data =>
    {
        RequireActiveWriter(data, owner);
        var item = OperationsRecords.Rows(data, "algorithms").SingleOrDefault(row => row.Text("id") == id);
        return Task.FromResult(OperationsRecords.ApplyAlgorithmDeletion(item, owner, expectedRevision));
    }, "users", "algorithms");
    Task<JsonObject[]> FindValidationTargets(string owner, string sourceHash, string language) => Read(data => OperationsRecords.Rows(data, "algorithms")
        .Where(item => OperationsRecords.IsActiveAlgorithm(item) && item.Text("ownerId") == owner &&
            item.Text("sourceHash") == sourceHash && item.Text("language", "javascript") == language)
        .Select(item => item.CloneObject()).ToArray(), "algorithms");
    Task<bool> SaveAlgorithmValidation(AlgorithmValidationWrite write) => Change(data =>
    {
        var active = OperationsRecords.Rows(data, "users").Any(user => user.Text("id") == write.Owner && user.Bool("active"));
        var item = OperationsRecords.Rows(data, "algorithms").SingleOrDefault(row => row.Text("id") == write.Id && row.Text("ownerId") == write.Owner);
        return Task.FromResult(active && OperationsRecords.ApplyValidationWrite(item, write));
    }, "users", "algorithms");
    private static void RequireActiveWriter(JsonObject data, string owner)
    {
        if (!OperationsRecords.Rows(data, "users").Any(user => user.Text("id") == owner && user.Bool("active")))
            throw new ServiceFault(403, "이용이 중지된 계정입니다.");
    }

    Task<JsonObject?> FindMatch(string id, string? owner = null) => Read(data =>
        OperationsRecords.Find(data, "matches", id, item => owner is null || item.Text("owner") == owner), "matches");
    Task<JsonObject?> FindMatchRequest(string owner, Guid requestKey) => Read(data => OperationsRecords.Rows(data, "matches")
        .SingleOrDefault(item => item.Text("owner") == owner && item.Text("requestKey") == requestKey.ToString())?.CloneObject(), "matches");
    Task<string[]> ActiveMatchIds(string owner) => Read(data => OperationsRecords.Rows(data, "matches")
        .Where(item => item.Text("owner") == owner && !item.Bool("completed")).Select(item => item.Text("id")).ToArray(), "matches");
    Task RegisterMatch(JsonObject match, string? userId, MatchAlgorithmSource? source, AlgorithmPublication? opponent = null) => Change(data =>
    {
        if (userId is not null) RequireActiveWriter(data, userId);
        if (source is not null)
        {
            var item = OperationsRecords.Find(data, "algorithms", source.Id, row => row.Text("ownerId") == userId);
            source.RequireCurrent(item);
        }
        if (opponent is not null && (userId is null || RequireOpponent(data, userId, opponent.Id, opponent.Revision) != opponent))
            throw AlgorithmPublication.Unavailable();
        JsonData.Array(data, "matches").Add(match);
        return Task.FromResult(true);
    }, source is null && opponent is null ? ["users", "matches"] : ["users", "matches", "algorithms"]);
    Task<JsonObject[]> PendingMatches() => Read(data => OperationsRecords.Rows(data, "matches")
        .Where(item => !item.Bool("completed") || !item.Bool("acknowledged")).Select(item => item.CloneObject()).ToArray(), "matches");
    Task FinalizeMatch(MatchCompletion completion) => Change(data =>
    {
        var match = JsonData.Find(data, "matches", completion.Id);
        if (OperationsRecords.ApplyMatchCompletion(match, completion) && completion.History is not null)
            JsonData.Array(data, "history").Add(completion.History.DeepClone());
        return Task.FromResult(true);
    }, "matches", "history");
    Task MarkMatchAcknowledged(string id) => Change(data =>
    {
        JsonData.Find(data, "matches", id)["acknowledged"] = true;
        return Task.FromResult(true);
    }, "matches");
    Task SetMatchStopReason(string id, string reason) => Change(data =>
    {
        JsonData.Find(data, "matches", id)["stopReason"] = reason;
        return Task.FromResult(true);
    }, "matches");
}

public interface ISourceStore
{
    Task<SourceReference> Put(Stream input, CancellationToken cancellationToken = default, string language = "javascript");
    FileStream Open(Guid key, string language = "javascript");
    Task<SourceReference> Describe(Guid key, string language = "javascript");
    Task<SourceReference> Copy(Guid key, ISourceStore destination, string language = "javascript");
    // A caller that permits repair must serialize publication and confirm there is no committed reference.
    Task<SourceReference> EnsureSnapshot(Guid key, SourceReference expected, Func<Stream> openSource, string language,
        Func<Task<bool>>? canReplaceCorruptSnapshot = null);
    Task Delete(Guid key, string language = "javascript");
}

public interface IMapStore
{
    Task<JsonArray> Registry();
    Task<JsonArray> Published();
    Task<JsonObject> Get(string id, int? revision = null, bool published = false);
    Task<JsonObject> Save(JsonObject document, int expectedRevision);
    Task<JsonObject> SetState(string id, JsonObject expected, int? publishRevision, bool? enabled);
    Task Reorder(string[] ids, string[] expectedIds);
}

public static class JsonData
{
    private static T Read<T>(JsonNode? node, string key, T fallback)
    {
        if (node is null) return fallback;
        if (node is not JsonObject obj) throw new ServiceFault(400, "객체 형식이 필요합니다.");
        if (obj[key] is null) return fallback;
        return obj[key] is JsonValue value && value.TryGetValue<T>(out var result) ? result : throw new ServiceFault(400, $"값의 형식을 확인하세요: {key}");
    }
    public static string Text(this JsonNode? node, string key, string fallback = "") => Read(node, key, fallback);
    public static int Int(this JsonNode? node, string key, int fallback = 0) => Read(node, key, fallback);
    public static bool Bool(this JsonNode? node, string key, bool fallback = false) => Read(node, key, fallback);
    public static JsonObject CloneObject(this JsonNode node) => (JsonObject)node.DeepClone();
    public static JsonObject Metadata(JsonObject node)
    {
        var result = node.CloneObject();
        result.Remove("sourceKey");
        result.Remove("source");
        result.Remove("validationAttempt");
        result.Remove("publication");
        if (AlgorithmPublication.From(node) is { } publication) result["publication"] = publication.Metadata();
        return result;
    }
    public static JsonArray Array(JsonObject data, string key) => (JsonArray)(data[key] ??= new JsonArray());
    public static JsonObject Find(JsonObject data, string collection, string id) =>
        Array(data, collection).OfType<JsonObject>().SingleOrDefault(item => item.Text("id") == id)
        ?? throw new ServiceFault(404, "대상을 찾을 수 없습니다.");
}
