using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace CoinHunter.Infrastructure.Storage;

public sealed class PostgreSqlMapStore(PostgreSqlAccountStore store, GameContent content) : IMapStore
{
    private const string Schema = PostgreSqlMigrations.Schema;
    private const string EntryFields = "id, draft_revision, published_revision, enabled, sort_order";
    private readonly MapCatalog catalog = new(content);

    public Task<JsonArray> Registry() => store.ReadTransaction(ReadRegistry);

    public Task<JsonArray> Published() => store.ReadTransaction(async (connection, transaction) =>
    {
        var entries = new List<JsonObject>();
        var documents = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        await using var command = new NpgsqlCommand($"""
            SELECT m.id, m.draft_revision, m.published_revision, m.enabled, m.sort_order, r.document
            FROM {Schema}.maps AS m
            JOIN {Schema}.map_revisions AS r ON r.map_id = m.id AND r.revision = m.published_revision
            WHERE m.enabled
            """, connection, transaction);
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync())
            {
                var entry = ReadEntry(reader);
                entries.Add(entry);
                var id = entry.Text("id");
                documents.Add(id, catalog.ValidateRevision(JsonNode.Parse(reader.GetString(5))!.AsObject(), id, entry.Int("publishedRevision")));
            }

        var maps = new JsonArray();
        foreach (var entry in catalog.Entries(entries, await ReadOrder(connection, transaction)).OfType<JsonObject>())
        {
            if (!entry.Bool("enabled") || entry["publishedRevision"] is null) continue;
            maps.Add(entry.Text("source") == "sample"
                ? catalog.ReadSample(entry, entry.Int("publishedRevision"))
                : documents[entry.Text("id")]);
        }
        return maps;
    });

    public Task<JsonObject> Get(string id, int? revision = null, bool published = false)
    {
        if (!MapRules.IdPattern().IsMatch(id)) throw new ServiceFault(404, "맵을 찾을 수 없습니다.");
        var sample = catalog.SampleEntry(id);
        if (sample is not null)
            return Task.FromResult(catalog.ReadSample(sample, MapCatalog.SelectRevision(sample, revision, published)));
        return store.ReadTransaction(async (connection, transaction) =>
        {
            var entry = await ReadEntry(connection, transaction, id) ?? throw new ServiceFault(404, "맵을 찾을 수 없습니다.");
            return await ReadRevision(connection, transaction, id, MapCatalog.SelectRevision(entry, revision, published));
        });
    }

    public Task<JsonObject> Save(JsonObject document, int expectedRevision) => store.WriteTransaction(async (connection, transaction) =>
    {
        var id = document.Text("id");
        if (!MapRules.IdPattern().IsMatch(id)) throw new ServiceFault(400, "맵 이름·설명을 확인하세요.");
        var entry = catalog.SampleEntry(id) ?? await ReadEntry(connection, transaction, id);
        var saved = catalog.PrepareDraft(document, expectedRevision, entry);
        if (entry is null)
        {
            await using var count = new NpgsqlCommand($"SELECT count(*)::int FROM {Schema}.maps", connection, transaction);
            entry = MapCatalog.NewEntry(id, catalog.SampleCount + (int)(await count.ExecuteScalarAsync())! + 1);
        }
        entry["draftRevision"] = saved.Int("revision");
        await WriteEntry(connection, transaction, entry);
        await InsertRevision(connection, transaction, saved);
        return saved;
    });

    public Task<JsonObject> SetState(string id, JsonObject expected, int? publishRevision, bool? enabled) =>
        store.WriteTransaction(async (connection, transaction) =>
        {
            if (!MapRules.IdPattern().IsMatch(id)) throw new ServiceFault(403, "관리자 맵을 선택하세요.");
            var entry = await ReadEntry(connection, transaction, id) ?? throw new ServiceFault(403, "관리자 맵을 선택하세요.");
            await catalog.ApplyState(entry, expected, publishRevision, enabled, revision => ReadRevision(connection, transaction, id, revision));
            await WriteEntry(connection, transaction, entry);
            return MapCatalog.WithSource(entry);
        });

    public Task Reorder(string[] ids, string[] expectedIds) => store.WriteTransaction(async (connection, transaction) =>
    {
        MapCatalog.ValidateOrder(await ReadRegistry(connection, transaction), ids, expectedIds);
        await WriteOrder(connection, transaction, ids);
        return true;
    });

    public async Task VerifyFileMapCutover(FileMapStore source)
    {
        if (!await source.HasSavedState()) return;
        var hasDatabaseMaps = await store.ReadTransaction(async (connection, transaction) =>
        {
            await using var command = new NpgsqlCommand($"""
                SELECT EXISTS (SELECT 1 FROM {Schema}.maps) OR EXISTS (SELECT 1 FROM {Schema}.map_display_order)
                """, connection, transaction);
            return await command.ExecuteScalarAsync() is true;
        });
        if (!hasDatabaseMaps)
            throw new ServiceFault(503, "기존 파일 맵이 있습니다. 운영 API를 시작하기 전에 maintenance migrate-maps --apply로 가져오세요.",
                "map_import_pending");
    }

    public async Task<(int Maps, int Revisions, bool AlreadyPresent)> ImportFileMaps(FileMapStore source, bool apply)
    {
        var (maps, order) = await source.ReadForImport();
        Task<(int, int, bool)> Import(NpgsqlConnection connection, NpgsqlTransaction transaction) =>
            ImportCatalog(connection, transaction, maps, order, apply);
        return apply ? await store.WriteTransaction(Import) : await store.ReadTransaction(Import);
    }

    internal async Task<(int Maps, int Revisions, bool AlreadyPresent)> ImportCatalog(
        NpgsqlConnection connection, NpgsqlTransaction transaction,
        List<(JsonObject Entry, List<JsonObject> Revisions)> maps, string[]? order, bool apply)
    {
        var revisions = maps.Sum(map => map.Revisions.Count);
        foreach (var (_, versions) in maps)
            foreach (var document in versions)
                PostgreSqlAccountStore.ValidateImportText(document, "maps");
        var existing = await ReadEntries(connection, transaction);
        var existingOrder = await ReadOrder(connection, transaction);
        if (existing.Count > 0 || existingOrder is not null)
        {
            if (existing.Count != maps.Count || !SameOrder(existingOrder, order))
                throw ImportConflict();
            foreach (var (entry, versions) in maps)
            {
                var id = entry.Text("id");
                var target = MapCatalog.Find(existing, id);
                if (target is null || target.Int("draftRevision") != entry.Int("draftRevision") ||
                    target.Int("publishedRevision") != entry.Int("publishedRevision") ||
                    target.Bool("enabled") != entry.Bool("enabled") || target.Int("order") != entry.Int("order"))
                    throw ImportConflict();
                foreach (var version in versions)
                    if (!JsonNode.DeepEquals(await ReadRevision(connection, transaction, id, version.Int("revision")), version))
                        throw ImportConflict();
            }
            return (maps.Count, revisions, true);
        }
        if (apply)
        {
            foreach (var (entry, versions) in maps)
            {
                await WriteEntry(connection, transaction, entry);
                foreach (var version in versions) await InsertRevision(connection, transaction, version);
            }
            if (order is not null) await WriteOrder(connection, transaction, order);
        }
        return (maps.Count, revisions, false);
    }

    private static bool SameOrder(string[]? existing, string[]? order) =>
        existing is null ? order is null : order is not null && existing.SequenceEqual(order);

    private static ServiceFault ImportConflict() =>
        new(409, "PostgreSQL에 파일과 다른 맵 또는 표시 순서가 저장되어 있습니다.", "map_import_conflict");

    private async Task<JsonArray> ReadRegistry(NpgsqlConnection connection, NpgsqlTransaction transaction) =>
        catalog.Entries(await ReadEntries(connection, transaction), await ReadOrder(connection, transaction));

    private static async Task<List<JsonObject>> ReadEntries(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand($"SELECT {EntryFields} FROM {Schema}.maps", connection, transaction);
        await using var reader = await command.ExecuteReaderAsync();
        var entries = new List<JsonObject>();
        while (await reader.ReadAsync()) entries.Add(ReadEntry(reader));
        return entries;
    }

    private static async Task<JsonObject?> ReadEntry(NpgsqlConnection connection, NpgsqlTransaction transaction, string id)
    {
        await using var command = new NpgsqlCommand($"SELECT {EntryFields} FROM {Schema}.maps WHERE id = $1", connection, transaction);
        command.Parameters.AddWithValue(id);
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadEntry(reader) : null;
    }

    private static JsonObject ReadEntry(NpgsqlDataReader reader) => new()
    {
        ["id"] = reader.GetString(0),
        ["draftRevision"] = reader.GetInt32(1),
        ["publishedRevision"] = reader.IsDBNull(2) ? null : JsonValue.Create(reader.GetInt32(2)),
        ["enabled"] = reader.GetBoolean(3),
        ["order"] = reader.GetInt32(4)
    };

    private async Task<JsonObject> ReadRevision(NpgsqlConnection connection, NpgsqlTransaction transaction, string id, int revision)
    {
        if (revision < 1) throw new ServiceFault(400, "맵 참조를 확인하세요.");
        await using var command = new NpgsqlCommand($"""
            SELECT document FROM {Schema}.map_revisions WHERE map_id = $1 AND revision = $2
            """, connection, transaction);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(revision);
        if (await command.ExecuteScalarAsync() is not string document)
            throw new ServiceFault(404, "맵 버전을 찾을 수 없습니다.");
        return catalog.ValidateRevision(JsonNode.Parse(document)!.AsObject(), id, revision);
    }

    private static async Task WriteEntry(NpgsqlConnection connection, NpgsqlTransaction transaction, JsonObject entry)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {Schema}.maps ({EntryFields}) VALUES ($1, $2, $3, $4, $5)
            ON CONFLICT (id) DO UPDATE SET draft_revision = EXCLUDED.draft_revision,
                published_revision = EXCLUDED.published_revision, enabled = EXCLUDED.enabled, sort_order = EXCLUDED.sort_order
            """, connection, transaction);
        command.Parameters.AddWithValue(entry.Text("id"));
        command.Parameters.AddWithValue(entry.Int("draftRevision"));
        command.Parameters.AddWithValue(NpgsqlDbType.Integer, entry["publishedRevision"] is null ? DBNull.Value : entry.Int("publishedRevision"));
        command.Parameters.AddWithValue(entry.Bool("enabled"));
        command.Parameters.AddWithValue(entry.Int("order"));
        await command.ExecuteNonQueryAsync();
    }

    private static async Task InsertRevision(NpgsqlConnection connection, NpgsqlTransaction transaction, JsonObject map)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {Schema}.map_revisions (map_id, revision, document) VALUES ($1, $2, $3)
            """, connection, transaction);
        command.Parameters.AddWithValue(map.Text("id"));
        command.Parameters.AddWithValue(map.Int("revision"));
        command.Parameters.AddWithValue(NpgsqlDbType.Jsonb, map.ToJsonString());
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string[]?> ReadOrder(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand($"SELECT ids FROM {Schema}.map_display_order WHERE singleton", connection, transaction);
        return (string[]?)await command.ExecuteScalarAsync();
    }

    private static async Task WriteOrder(NpgsqlConnection connection, NpgsqlTransaction transaction, string[] ids)
    {
        await using var command = new NpgsqlCommand($"""
            INSERT INTO {Schema}.map_display_order (singleton, ids) VALUES (true, $1)
            ON CONFLICT (singleton) DO UPDATE SET ids = EXCLUDED.ids
            """, connection, transaction);
        command.Parameters.AddWithValue(ids);
        await command.ExecuteNonQueryAsync();
    }
}
