using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CoinHunter.Contracts;

namespace CoinHunter.Infrastructure.Storage;

// Generated at build time from the existing JS rules, strategy templates and bundled maps.
public sealed class GameContent(StorageSettings settings)
{
    public string PreflightHash { get; } = CSharpArtifactKeys.Hash(File.ReadAllBytes(Path.Combine(settings.BackendRoot,"contracts/generated/algorithm-preflight.json")));
    public JsonObject Value { get; } = JsonNode.Parse(File.ReadAllText(Path.Combine(settings.BackendRoot, "contracts/generated/game-content.json")))!.AsObject();
    public JsonObject Defaults => Value["defaults"]!.CloneObject();
    public JsonObject Limits => Value["limits"]!.CloneObject();
    public JsonObject Contract => Value["contract"]!.CloneObject();
    public JsonObject ContractFor(string language,bool policy=false) => language == "csharp"&&policy ? Value["contracts"]!["csharpPolicy"]!.CloneObject() : language == "javascript" ? Contract :
        Value["contracts"]?[language] is JsonObject contract ? contract.CloneObject() : throw new ServiceFault(503, "이 언어의 작성 규약이 준비되지 않았습니다.");
}

public static partial class MapRules
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    public static partial Regex IdPattern();
    public static void Validate(JsonObject map, GameContent content, bool published)
    {
        if (map.Int("schemaVersion") != 1 || !IdPattern().IsMatch(map.Text("id")) || map.Int("revision") < 1 ||
            string.IsNullOrWhiteSpace(map.Text("name")) || map.Text("name").Length > 100 || map.Text("description").Length > 2000)
            throw new ServiceFault(400, "맵 이름·설명을 확인하세요.");
        var columns = map.Int("columns"); var rows = map.Int("rows");
        if (columns is < 4 or > 40 || rows is < 4 or > 30 || map["tiles"] is not JsonArray tiles || tiles.Count != columns * rows)
            throw new ServiceFault(400, "잘못된 맵 크기입니다.");
        if (tiles.Any(tile => tile is not JsonValue value || !value.TryGetValue<int>(out _))) throw new ServiceFault(400, "타일은 정수만 사용할 수 있습니다.");
        var cells = tiles.Select(tile => tile!.GetValue<int>()).ToArray();
        if (cells.Any(tile => !new[] { -1, 0, 10, 30, 100, 200, 500 }.Contains(tile)) ||
            new[] { 0, columns - 1, columns * (rows - 1), cells.Length - 1 }.Any(i => cells[i] != 0))
            throw new ServiceFault(400, "타일과 빈 시작 위치를 확인하세요.");
        if (map["settings"] is not JsonObject settings || settings.Any(pair => !content.Limits.ContainsKey(pair.Key) && pair.Key != "hurryUpRemovalIntervalMs"))
            throw new ServiceFault(400, "지원하지 않는 맵 옵션입니다.");
        foreach (var (key, limits) in content.Limits)
        {
            var number = settings.Int(key, -1);
            if (number < limits![0]!.GetValue<int>() || number > limits[1]!.GetValue<int>())
                throw new ServiceFault(400, $"맵 옵션 범위를 확인하세요: {key}");
        }
        if (settings["hurryUpRemovalIntervalMs"] is JsonNode intervals)
        {
            if (intervals is not JsonObject obj || obj.Any(pair => !new[] { "10", "30", "100", "200", "500" }.Contains(pair.Key) || pair.Value is not JsonValue value || !value.TryGetValue<int>(out var interval) || interval is < 100 or > 60000))
                throw new ServiceFault(400, "코인 소멸 간격을 확인하세요.");
        }
        if (!published) return;
        for (var y = 0; y < rows; y++)
            for (var x = 0; x < columns; x++)
                if (cells[y * columns + x] != cells[y * columns + columns - x - 1] || cells[y * columns + x] != cells[(rows - y - 1) * columns + x])
                    throw new ServiceFault(400, "맵은 상하좌우 대칭이어야 합니다.");
        if (!cells.Any(cell => cell > 0)) throw new ServiceFault(400, "코인을 하나 이상 배치하세요.");
        var seen = new HashSet<int> { 0 }; var queue = new Queue<int>(); queue.Enqueue(0);
        while (queue.TryDequeue(out var i))
            foreach (var next in new[] { i % columns > 0 ? i - 1 : -1, i % columns + 1 < columns ? i + 1 : -1, i - columns, i + columns })
                if (next >= 0 && next < cells.Length && cells[next] != -1 && seen.Add(next)) queue.Enqueue(next);
        if (cells.Where((cell, i) => cell != -1 && !seen.Contains(i)).Any())
            throw new ServiceFault(400, "시작점과 모든 이동 가능 공간이 연결되어야 합니다.");
    }
}

public sealed class FileMapStore(StorageSettings settings, GameContent content, IAccountStore writerLease) : IMapStore
{
    private readonly SemaphoreSlim gate = new(1);
    private readonly MapCatalog catalog = new(content);
    private string RegistryPath => Path.Combine(settings.DataRoot, "maps/registry.json");
    private Task<JsonObject> Custom() => AtomicFile.Read(RegistryPath, new JsonObject { ["schemaVersion"] = 1, ["maps"] = new JsonArray() });
    private static IEnumerable<JsonObject> CustomEntries(JsonObject registry) => registry["maps"]!.AsArray().OfType<JsonObject>();
    private static string[]? DisplayOrder(JsonObject registry) =>
        (registry["displayOrder"] as JsonArray)?.Select(id => id!.GetValue<string>()).ToArray();
    internal async Task<bool> HasSavedState()
    {
        var registry = await Custom();
        return registry["maps"] is not JsonArray { Count: 0 } || registry["displayOrder"] is not null;
    }

    private async Task<JsonArray> Entries()
    {
        _ = writerLease; // Same process owns the only operations writer lease.
        var custom = await Custom();
        return catalog.Entries(CustomEntries(custom), DisplayOrder(custom));
    }
    public async Task<JsonArray> Registry() { await gate.WaitAsync(); try { return await Entries(); } finally { gate.Release(); } }
    public async Task<JsonArray> Published()
    {
        await gate.WaitAsync();
        try
        {
            var maps = new JsonArray();
            foreach (var entry in (await Entries()).OfType<JsonObject>().Where(entry => entry.Bool("enabled") && entry["publishedRevision"] is not null))
                maps.Add(await Read(entry, entry.Int("publishedRevision")));
            return maps;
        }
        finally { gate.Release(); }
    }

    private async Task<JsonObject> Read(JsonObject entry, int revision)
    {
        var id = entry.Text("id");
        if (!MapRules.IdPattern().IsMatch(id) || revision < 1) throw new ServiceFault(400, "맵 참조를 확인하세요.");
        if (entry.Text("source") == "sample") return catalog.ReadSample(entry, revision);
        var map = await AtomicFile.Read(Path.Combine(settings.DataRoot, "maps", id, revision + ".json"), new JsonObject());
        return catalog.ValidateRevision(map, id, revision);
    }
    public async Task<JsonObject> Get(string id, int? revision = null, bool published = false)
    {
        await gate.WaitAsync();
        try
        {
            var entry = MapCatalog.Find((await Entries()).OfType<JsonObject>(), id) ?? throw new ServiceFault(404, "맵을 찾을 수 없습니다.");
            return await Read(entry, MapCatalog.SelectRevision(entry, revision, published));
        }
        finally { gate.Release(); }
    }
    public async Task<JsonObject> Save(JsonObject document, int expectedRevision)
    {
        await gate.WaitAsync();
        try
        {
            var id = document.Text("id"); var entries = await Entries();
            var saved = catalog.PrepareDraft(document, expectedRevision, MapCatalog.Find(entries.OfType<JsonObject>(), id));
            var registry = await Custom(); var list = registry["maps"]!.AsArray();
            var entry = MapCatalog.Find(CustomEntries(registry), id);
            if (entry is null)
            {
                entry = MapCatalog.NewEntry(id, entries.Count + 1);
                list.Add(entry);
            }
            entry["draftRevision"] = expectedRevision + 1;
            await AtomicFile.Json(Path.Combine(settings.DataRoot, "maps", id, $"{expectedRevision + 1}.json"), saved);
            await AtomicFile.Json(RegistryPath, registry);
            return saved;
        }
        finally { gate.Release(); }
    }
    public async Task<JsonObject> SetState(string id, JsonObject expected, int? publishRevision, bool? enabled)
    {
        await gate.WaitAsync();
        try
        {
            var registry = await Custom();
            var entry = MapCatalog.Find(CustomEntries(registry), id) ?? throw new ServiceFault(403, "관리자 맵을 선택하세요.");
            var readEntry = MapCatalog.WithSource(entry);
            await catalog.ApplyState(entry, expected, publishRevision, enabled, revision => Read(readEntry, revision));
            await AtomicFile.Json(RegistryPath, registry);
            return MapCatalog.WithSource(entry);
        }
        finally { gate.Release(); }
    }
    public async Task Reorder(string[] ids, string[] expectedIds)
    {
        await gate.WaitAsync();
        try
        {
            MapCatalog.ValidateOrder(await Entries(), ids, expectedIds);
            var registry = await Custom(); registry["displayOrder"] = new JsonArray(ids.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray());
            await AtomicFile.Json(RegistryPath, registry);
        }
        finally { gate.Release(); }
    }

    internal async Task<(List<(JsonObject Entry, List<JsonObject> Revisions)> Maps, string[]? Order)> ReadForImport()
    {
        await gate.WaitAsync();
        try
        {
            var registry = await Custom();
            if (registry.Int("schemaVersion") != 1 || registry["maps"] is not JsonArray rows ||
                rows.Any(row => row is not JsonObject) ||
                registry["displayOrder"] is not null &&
                (registry["displayOrder"] is not JsonArray ordered ||
                 ordered.Any(value => value is not JsonValue text || !text.TryGetValue<string>(out _))))
                throw new ServiceFault(400, "파일 맵 목록 형식을 확인하세요.");
            var order = DisplayOrder(registry);
            if (order is not null && (order.Any(id => !MapRules.IdPattern().IsMatch(id)) || order.Distinct().Count() != order.Length))
                throw new ServiceFault(400, "파일 맵 표시 순서를 확인하세요.");
            var maps = new List<(JsonObject Entry, List<JsonObject> Revisions)>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in CustomEntries(registry))
            {
                var id = row.Text("id");
                var published = row.Int("publishedRevision");
                var draft = row.Int("draftRevision", published);
                if (!MapRules.IdPattern().IsMatch(id) || !ids.Add(id) || catalog.SampleEntry(id) is not null ||
                    draft < 1 || published < 0 || published > draft || row["publishedRevision"] is not null && published == 0 ||
                    row["enabled"] is null || row.Bool("enabled") && published == 0)
                    throw new ServiceFault(400, $"파일 맵 상태를 확인하세요. ({id})");
                var entry = MapCatalog.WithSource(row);
                entry["draftRevision"] = draft;
                entry["order"] = row.Int("order");
                var versions = new List<JsonObject>();
                for (long version = 1; version <= draft; version++)
                {
                    var map = await Read(entry, (int)version);
                    if (published == version) MapRules.Validate(map, content, true);
                    versions.Add(map);
                }
                maps.Add((entry, versions));
            }
            return (maps, order);
        }
        finally { gate.Release(); }
    }
}
