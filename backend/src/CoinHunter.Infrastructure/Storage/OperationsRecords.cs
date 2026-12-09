using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using Microsoft.AspNetCore.WebUtilities;

namespace CoinHunter.Infrastructure.Storage;

public sealed record AlgorithmWrite(string Owner, string? Id, string Name, int ExpectedRevision, Guid SourceKey, string? SourceHash, string? Language, JsonObject? Validation = null);
public sealed record AlgorithmValidationWrite(string Owner, string Id, int Revision, Guid SourceKey, JsonObject Validation,
    string? Language, string? SourceHash, Guid? Attempt, bool Begin);
public sealed record MatchCompletion(string Id, string ResultHash, JsonObject? Snapshot, JsonNode? Recording, JsonObject? History);
public sealed record MatchAlgorithmSource(string Id, int Revision, Guid SourceKey)
{
    public static MatchAlgorithmSource FromSaved(JsonObject? item, int? expectedRevision)
    {
        if (item is null || !OperationsRecords.IsActiveAlgorithm(item))
            throw new ServiceFault(404, "선택한 저장 알고리즘을 사용할 수 없습니다. 다른 코드를 선택하세요.", "match_algorithm_unavailable");
        var revision = item.Int("revision");
        if (expectedRevision.HasValue && expectedRevision.Value != revision) throw RevisionConflict();
        return new(item.Text("id"), revision, Guid.Parse(item.Text("sourceKey")));
    }

    internal void RequireCurrent(JsonObject? item)
    {
        if (FromSaved(item, Revision) != this) throw RevisionConflict();
    }

    private static ServiceFault RevisionConflict() =>
        new(409, "선택한 알고리즘이 수정되었습니다. 최신 코드를 다시 선택하세요.", "match_algorithm_changed");
}

public sealed record OperationsPage
{
    public int Offset { get; }
    public int Limit { get; }

    public OperationsPage(int offset, int limit)
    {
        if (limit is < 1 or > 100 || offset < 0 || offset > int.MaxValue - 100)
            throw new ServiceFault(400, "목록 크기는 1~100이며 시작 위치는 0 이상의 범위여야 합니다.");
        Offset = offset;
        Limit = limit;
    }
}

public sealed record OperationsList(JsonArray Items, int? NextOffset);

public sealed record HistoryCursor(string PlayedAt, string Id)
{
    public string Encode() => WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new[] { PlayedAt, Id }));

    public static HistoryCursor? Decode(string? token)
    {
        if (token is null) return null;
        try
        {
            if (token.Length is > 0 and <= 512)
            {
                using var document = JsonDocument.Parse(WebEncoders.Base64UrlDecode(token));
                var parts = document.RootElement;
                if (parts.ValueKind == JsonValueKind.Array && parts.GetArrayLength() == 2 &&
                    TryReadTimestamp(parts[0], out var playedAt) && parts[1].ValueKind == JsonValueKind.String &&
                    parts[1].GetString() is { Length: 36 } id && Guid.TryParseExact(id, "D", out _))
                    return new(playedAt, id);
            }
        }
        catch (Exception error) when (error is FormatException or JsonException or ArgumentException or InvalidOperationException) { }
        throw new ServiceFault(400, "경기 이력의 다음 페이지 정보가 올바르지 않습니다.");
    }

    private static bool TryReadTimestamp(JsonElement element, [NotNullWhen(true)] out string? playedAt)
    {
        playedAt = element.ValueKind == JsonValueKind.String ? element.GetString() : null;
        // Old history rows can lack a timestamp. Preserve the empty sort key used by both stores.
        return playedAt is not null && (playedAt.Length == 0 ||
            playedAt.Length >= 20 && playedAt[10] == 'T' &&
            (playedAt.EndsWith('Z') || playedAt[^6] is '+' or '-') && element.TryGetDateTimeOffset(out _));
    }
}

public sealed record HistoryPage
{
    public int Limit { get; }
    public HistoryCursor? After { get; }

    public HistoryPage(int limit, HistoryCursor? after)
    {
        if (limit is < 1 or > 100) throw new ServiceFault(400, "목록 크기는 1~100이어야 합니다.");
        Limit = limit;
        After = after;
    }
}

public sealed record HistoryList(JsonArray Items, HistoryCursor? NextCursor);

internal static class OperationsRecords
{
    public static bool IsActiveAlgorithm(JsonObject item) => item["deletedAt"] is null;

    public static IEnumerable<JsonObject> Rows(JsonObject data, string collection) =>
        JsonData.Array(data, collection).OfType<JsonObject>();

    public static JsonObject? Find(JsonObject data, string collection, string id, Func<JsonObject, bool> visible) =>
        Rows(data, collection).SingleOrDefault(item => item.Text("id") == id && visible(item))?.CloneObject();

    public static OperationsList Page(IEnumerable<JsonObject> rows, OperationsPage? page)
    {
        if (page is not null) rows = rows.Skip(page.Offset).Take(page.Limit + 1);
        return List(rows, page);
    }

    public static OperationsList List(IEnumerable<JsonObject> rows, OperationsPage? page)
    {
        var items = new JsonArray();
        foreach (var row in rows)
        {
            if (page is not null && items.Count == page.Limit)
                return new(items, page.Offset + page.Limit);
            items.Add(row.DeepClone());
        }
        return new(items, null);
    }

    public static HistoryList HistoryPage(IEnumerable<JsonObject> rows, HistoryPage? page)
    {
        if (page?.After is { } after)
            rows = rows.Where(item =>
            {
                var date = string.CompareOrdinal(item.Text("playedAt"), after.PlayedAt);
                return date < 0 || date == 0 && string.CompareOrdinal(item.Text("id"), after.Id) < 0;
            });
        rows = rows.OrderByDescending(item => item.Text("playedAt"), StringComparer.Ordinal)
            .ThenByDescending(item => item.Text("id"), StringComparer.Ordinal);
        if (page is not null) rows = rows.Take(page.Limit + 1);
        return HistoryResults(rows, page);
    }

    public static HistoryList HistoryResults(IEnumerable<JsonObject> rows, HistoryPage? page)
    {
        var items = new JsonArray();
        foreach (var row in rows)
        {
            if (page is not null && items.Count == page.Limit)
            {
                var last = items[^1];
                return new(items, new(last.Text("playedAt"), last.Text("id")));
            }
            items.Add(row.DeepClone());
        }
        return new(items, null);
    }

    public static JsonObject ApplyAlgorithmWrite(JsonObject? current, AlgorithmWrite write)
    {
        if (string.IsNullOrWhiteSpace(write.Name) || write.Name.Trim().Length > 80)
            throw new ServiceFault(400, "이름은 1~80자로 입력하세요.");
        if (write.Id is not null)
        {
            if (current is null || current.Text("ownerId") != write.Owner || !IsActiveAlgorithm(current))
                throw new ServiceFault(404, "알고리즘을 찾을 수 없습니다.");
            if (current.Int("revision") != write.ExpectedRevision)
                throw new ServiceFault(409, "다른 창에서 저장했습니다. 다시 불러오거나 새 이름으로 저장하세요.");
        }

        var language = write.Language ?? current.Text("language", "javascript");
        if (language is not ("javascript" or "csharp"))
            throw new ServiceFault(400, "지원하지 않는 코드 저장 언어입니다.");
        if (language == "csharp" && !CSharpArtifactKeys.Valid(write.SourceHash))
            throw new ServiceFault(400, "C# 코드의 내용 해시가 필요합니다.");

        var now = DateTimeOffset.UtcNow.ToString("O");
        var item = current ?? new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["ownerId"] = write.Owner, ["createdAt"] = now };
        item["name"] = write.Name.Trim();
        item["language"] = language;
        item["revision"] = item.Int("revision") + 1;
        item["sourceKey"] = write.SourceKey.ToString();
        item["sourceHash"] = write.SourceHash;
        item["updatedAt"] = now;
        item["validation"] = write.Validation?.CloneObject() ?? new JsonObject { ["state"] = "unverified", ["message"] = "저장됨 · 코드 검사가 필요합니다." };
        if (write.Validation is null && language == "csharp") item["validation"]!["executionAllowed"] = false;
        item.Remove("validationAttempt");
        return item;
    }

    public static bool ApplyAlgorithmDeletion([NotNullWhen(true)] JsonObject? item, string owner, int expectedRevision)
    {
        if (item is null || item.Text("ownerId") != owner)
            throw new ServiceFault(404, "알고리즘을 찾을 수 없습니다.");
        if (!IsActiveAlgorithm(item)) return false;
        if (item.Int("revision") != expectedRevision)
            throw new ServiceFault(409, "알고리즘이 수정되었습니다. 최신 버전을 확인한 뒤 다시 삭제하세요.");

        item["deletedAt"] = DateTimeOffset.UtcNow.ToString("O");
        item.Remove("publication");
        return true;
    }

    public static bool ApplyValidationWrite(JsonObject? item, AlgorithmValidationWrite write)
    {
        if (item is null || !IsActiveAlgorithm(item) ||
            item.Int("revision") != write.Revision || item.Text("sourceKey") != write.SourceKey.ToString()) return false;
        if (write.Language is not null && item.Text("language", "javascript") != write.Language ||
            write.SourceHash is not null && item.Text("sourceHash") != write.SourceHash) return false;
        if (item.Text("language") == "csharp" && (write.Language != "csharp" || write.SourceHash != item.Text("sourceHash") ||
            write.Validation["sourceHash"] is not null && write.Validation.Text("sourceHash") != write.SourceHash)) return false;
        if (write.Begin)
        {
            if (write.Attempt is null || write.Attempt == Guid.Empty) throw new ArgumentException("Validation attempt required.");
            item["validationAttempt"] = write.Attempt.Value.ToString();
        }
        else if (item.Text("validationAttempt") != (write.Attempt?.ToString() ?? "")) return false;
        item["validation"] = write.Validation.DeepClone();
        return true;
    }

    public static bool ApplyMatchCompletion(JsonObject match, MatchCompletion completion)
    {
        if (match.Bool("applied"))
        {
            if (match.Text("resultHash") != completion.ResultHash)
                throw new ServiceFault(409, "상충하는 최종 결과입니다.");
            return false;
        }
        if (completion.History is { } history &&
            (history.Text("id") != completion.Id || history.Text("matchId") != completion.Id ||
             match.Text("owner") != "user:" + history.Text("ownerId")))
            throw new ServiceFault(409, "경기 기록의 경기 ID 또는 소유자가 일치하지 않습니다.");

        match["resultHash"] = completion.ResultHash;
        match["resultFinalized"] = true;
        match["completed"] = true;
        match["applied"] = true;
        match["finalSnapshot"] = completion.Snapshot?.DeepClone();
        match["recording"] = completion.Recording?.DeepClone();
        return true;
    }
}
