using System.Text.Json.Nodes;

namespace CoinHunter.Infrastructure.Storage;

internal sealed class MapCatalog(GameContent content)
{
    private IEnumerable<JsonObject> Samples => content.Value["samples"]!.AsArray().OfType<JsonObject>();
    public int SampleCount => content.Value["samples"]!.AsArray().Count;
    public JsonObject? SampleEntry(string id) =>
        Samples.Select(sample => sample["entry"]!.AsObject()).SingleOrDefault(entry => entry.Text("id") == id);

    public JsonArray Entries(IEnumerable<JsonObject> custom, string[]? displayOrder)
    {
        var values = Samples.Select(sample => sample["entry"]!.CloneObject())
            .Concat(custom.Select(entry => WithSource(entry)))
            .OrderBy(entry => entry.Int("order")).ThenBy(entry => entry.Text("id")).ToList();
        if (values.Select(entry => entry.Text("id")).Distinct().Count() != values.Count)
            throw new InvalidDataException("Duplicate map id.");
        if (displayOrder is not null)
        {
            var positions = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < displayOrder.Length; i++) positions.TryAdd(displayOrder[i], i);
            values = values.OrderBy(entry => positions.GetValueOrDefault(entry.Text("id"), int.MaxValue)).ToList();
            for (var i = 0; i < values.Count; i++) values[i]["order"] = i + 1;
        }
        return new JsonArray(values.ToArray());
    }

    public static JsonObject? Find(IEnumerable<JsonObject> entries, string id) =>
        entries.SingleOrDefault(entry => entry.Text("id") == id);

    public static JsonObject WithSource(JsonObject entry)
    {
        var value = entry.CloneObject();
        value["source"] = "custom";
        return value;
    }

    public static int SelectRevision(JsonObject entry, int? revision, bool published)
    {
        if (published && (!entry.Bool("enabled") || entry["publishedRevision"] is null))
            throw new ServiceFault(404, "게시된 맵을 찾을 수 없습니다.");
        return revision ?? (published ? entry.Int("publishedRevision") : entry.Int("draftRevision", entry.Int("publishedRevision")));
    }

    public JsonObject ReadSample(JsonObject entry, int revision) =>
        ValidateRevision(Samples.Single(sample => sample["entry"].Text("id") == entry.Text("id"))["document"]!.CloneObject(),
            entry.Text("id"), revision);

    public JsonObject ValidateRevision(JsonObject map, string id, int revision)
    {
        if (map.Text("id") != id || map.Int("revision") != revision) throw new ServiceFault(404, "맵 버전을 찾을 수 없습니다.");
        MapRules.Validate(map, content, false);
        return map;
    }

    public JsonObject PrepareDraft(JsonObject document, int expectedRevision, JsonObject? current)
    {
        if (current?.Text("source") == "sample") throw new ServiceFault(403, "기본 샘플은 읽기 전용입니다.");
        if ((current?.Int("draftRevision") ?? 0) != expectedRevision)
            throw new ServiceFault(409, "맵이 변경되었습니다. 최신 버전을 다시 불러오세요.");
        var saved = document.CloneObject();
        saved["schemaVersion"] = 1;
        saved["revision"] = expectedRevision + 1;
        MapRules.Validate(saved, content, false);
        return saved;
    }

    public static JsonObject NewEntry(string id, int order) =>
        new() { ["id"] = id, ["publishedRevision"] = null, ["enabled"] = false, ["order"] = order };

    public async Task ApplyState(JsonObject entry, JsonObject expected, int? publishRevision, bool? enabled, Func<int, Task<JsonObject>> read)
    {
        if (expected.Int("draftRevision") < 1 || expected["publishedRevision"] is not null && expected.Int("publishedRevision") < 1 || expected["enabled"] is null)
            throw new ServiceFault(400, "이전 맵 상태를 확인하세요.");
        _ = expected.Bool("enabled");
        foreach (var key in new[] { "draftRevision", "publishedRevision", "enabled" })
            if (!expected.ContainsKey(key) || !JsonNode.DeepEquals(entry[key], expected[key]))
                throw new ServiceFault(409, "맵 상태가 변경되었습니다. 최신 목록을 확인하세요.");
        if (publishRevision is int revision)
        {
            if (entry.Int("draftRevision") != revision) throw new ServiceFault(409, "최신 저장 버전만 게시할 수 있습니다.");
            MapRules.Validate(await read(revision), content, true);
            if (entry["publishedRevision"] is null) entry["enabled"] = true;
            entry["publishedRevision"] = revision;
        }
        else
        {
            if (entry["publishedRevision"] is null || enabled is null) throw new ServiceFault(400, "게시된 맵과 표시 설정을 확인하세요.");
            entry["enabled"] = enabled;
        }
    }

    public static void ValidateOrder(JsonArray entries, string[] ids, string[] expectedIds)
    {
        var current = entries.Select(entry => entry.Text("id")).ToArray();
        if (!expectedIds.SequenceEqual(current)) throw new ServiceFault(409, "맵 순서가 변경되었습니다.");
        if (ids.Length != current.Length || ids.Distinct().Count() != ids.Length || ids.Except(current).Any())
            throw new ServiceFault(400, "전체 맵을 중복 없이 지정하세요.");
    }
}
