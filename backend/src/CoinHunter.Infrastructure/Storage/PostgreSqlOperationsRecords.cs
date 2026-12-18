using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace CoinHunter.Infrastructure.Storage;

public sealed partial class PostgreSqlAccountStore
{
    private const string ActiveAlgorithm = "payload->>'deletedAt' IS NULL";
    private const string PublicationId = "a.payload->'publication'->>'id'";
    private static string ActiveOpponents => $"""
        FROM {Schema}.algorithms a JOIN {Schema}.users u ON u.id = a.owner_id
        WHERE a.payload->>'deletedAt' IS NULL AND {PublicationId} IS NOT NULL
        AND a.owner_id <> $1 AND u.payload->'active' = 'true'::jsonb
        """;

    public Task<JsonObject[]> ListOpponents(string owner) => ReadDatabase(async () =>
    {
        await using var command = database.CreateCommand($"""
            SELECT jsonb_build_object(
                'id', a.payload->'publication'->'id', 'revision', a.payload->'publication'->'revision',
                'name', a.payload->'publication'->'name', 'language', a.payload->'publication'->'language',
                'nickname', COALESCE(u.payload->>'nickname', '플레이어'))
            {ActiveOpponents} ORDER BY a.ordinal
            """);
        AddParameters(command, owner);
        return (await ReadRecords(command)).ToArray();
    });

    private static string OpponentLookup => $"""
        SELECT a.payload->'publication' {ActiveOpponents} AND {PublicationId} = $2
        """;

    public async Task<AlgorithmPublication> FindOpponent(string owner, string id, int revision)
    {
        var row = await Lookup(OpponentLookup, owner, id);
        if (row is null || row.Int("revision") != revision) throw AlgorithmPublication.Unavailable();
        return AlgorithmPublication.Read(row);
    }

    public Task<JsonObject?> SetPublication(string owner, string id, int? revision, string? expectedPublicationId) =>
        WriteTransaction(async (connection, transaction) =>
        {
            await RequireActiveWriter(connection, transaction, owner);
            var item = await ReadAlgorithmForWrite(connection, transaction, owner, id);
            var result = AlgorithmPublication.Change(item, revision, expectedPublicationId);
            await WriteRecord(connection, transaction, "algorithms", item!);
            return result;
        });

    public Task<JsonObject?> FindActiveUser(string id) =>
        Lookup($"SELECT payload FROM {Schema}.users WHERE id = $1 AND payload->'active' = 'true'::jsonb", id);

    public Task<JsonObject?> FindAlgorithm(string owner, string id, bool history = false) =>
        Lookup(history
            ? $"SELECT payload FROM {Schema}.history WHERE owner_id = $1 AND id = $2"
            : $"SELECT payload FROM {Schema}.algorithms WHERE owner_id = $1 AND id = $2 AND {ActiveAlgorithm}", owner, id);

    public Task<OperationsList> ListAlgorithms(string owner, OperationsPage? page = null) =>
        ReadList($"SELECT payload FROM {Schema}.algorithms WHERE owner_id = $1 AND {ActiveAlgorithm} ORDER BY ordinal", owner, page);

    public Task<HistoryList> ListHistory(string owner, HistoryPage? page = null) => ReadDatabase(async () =>
    {
        const string playedAt = """COALESCE(payload->>'playedAt', '') COLLATE "C" """;
        const string id = """id COLLATE "C" """;
        var sql = $"SELECT payload FROM {Schema}.history WHERE owner_id = $1";
        if (page?.After is not null) sql += $" AND ({playedAt}, {id}) < ($2, $3)";
        sql += $" ORDER BY {playedAt} DESC, {id} DESC";
        if (page is not null) sql += page.After is null ? " LIMIT $2" : " LIMIT $4";
        await using var command = database.CreateCommand(sql);
        AddParameters(command, owner);
        if (page?.After is { } after) AddParameters(command, after.PlayedAt, after.Id);
        if (page is not null) AddParameters(command, page.Limit + 1);
        return OperationsRecords.HistoryResults(await ReadRecords(command), page);
    });

    public Task<JsonObject> SaveAlgorithm(AlgorithmWrite write) => WriteTransaction(async (connection, transaction) =>
    {
        await RequireActiveWriter(connection, transaction, write.Owner);
        var current = write.Id is null ? null : await ReadAlgorithmForWrite(connection, transaction, write.Owner, write.Id);
        var item = OperationsRecords.ApplyAlgorithmWrite(current, write);
        await WriteRecord(connection, transaction, "algorithms", item);
        return item;
    });

    public Task SoftDeleteAlgorithm(string owner, string id, int expectedRevision) => WriteTransaction(async (connection, transaction) =>
    {
        await RequireActiveWriter(connection, transaction, owner);
        var item = await ReadAlgorithmForWrite(connection, transaction, owner, id);
        if (!OperationsRecords.ApplyAlgorithmDeletion(item, owner, expectedRevision)) return false;
        await WriteRecord(connection, transaction, "algorithms", item);
        return true;
    });

    private static async Task RequireActiveWriter(NpgsqlConnection connection, NpgsqlTransaction transaction, string ownerId)
    {
        await using var owner = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT 1 FROM {Schema}.users WHERE id = $1 AND payload->'active' = 'true'::jsonb)
            """, connection, transaction);
        AddParameters(owner, ownerId);
        if (await owner.ExecuteScalarAsync() is not true) throw new ServiceFault(403, "이용이 중지된 계정입니다.");
    }

    public Task<JsonObject[]> FindValidationTargets(string owner, string sourceHash, string language) => ReadDatabase(async () =>
    {
        await using var command = database.CreateCommand($"""
            SELECT payload FROM {Schema}.algorithms
            WHERE owner_id = $1 AND {ActiveAlgorithm} AND payload->>'sourceHash' = $2 AND COALESCE(payload->>'language', 'javascript') = $3
            ORDER BY ordinal
            """);
        AddParameters(command, owner, sourceHash, language);
        return (await ReadRecords(command)).ToArray();
    });

    public Task<bool> SaveAlgorithmValidation(AlgorithmValidationWrite write) => WriteTransaction(async (connection, transaction) =>
    {
        var item = await ReadAlgorithmForWrite(connection, transaction, write.Owner, write.Id, requireActiveUser: true);
        if (item is null || !OperationsRecords.ApplyValidationWrite(item, write)) return false;
        await WriteRecord(connection, transaction, "algorithms", item);
        return true;
    });

    public Task<JsonObject?> FindMatch(string id, string? owner = null) => owner is null
        ? Lookup($"SELECT payload FROM {Schema}.matches WHERE id = $1", id)
        : Lookup($"SELECT payload FROM {Schema}.matches WHERE id = $1 AND payload->>'owner' = $2", id, owner);

    public Task<JsonObject?> FindMatchRequest(string owner, Guid requestKey) =>
        Lookup($"SELECT payload FROM {Schema}.matches WHERE payload->>'owner' = $1 AND payload->>'requestKey' = $2", owner, requestKey.ToString());

    public Task<string[]> ActiveMatchIds(string owner) => ReadDatabase(async () =>
    {
        await using var command = database.CreateCommand($"""
            SELECT id FROM {Schema}.matches
            WHERE payload->>'owner' = $1 AND payload->>'completed' IS DISTINCT FROM 'true' ORDER BY ordinal
            """);
        AddParameters(command, owner);
        await using var reader = await command.ExecuteReaderAsync();
        var ids = new List<string>();
        while (await reader.ReadAsync()) ids.Add(reader.GetString(0));
        return ids.ToArray();
    });

    public Task RegisterMatch(JsonObject match, string? userId, MatchAlgorithmSource? source, AlgorithmPublication? opponent = null) => WriteTransaction(async (connection, transaction) =>
    {
        if (userId is not null) await RequireActiveWriter(connection, transaction, userId);
        if (source is not null)
            source.RequireCurrent(userId is null ? null : await ReadAlgorithmForWrite(connection, transaction, userId, source.Id));
        if (opponent is not null)
        {
            await using var command = new NpgsqlCommand(OpponentLookup, connection, transaction);
            AddParameters(command, userId ?? "", opponent.Id);
            if (userId is null || await ReadOne(command) is not { } row || AlgorithmPublication.Read(row) != opponent)
                throw AlgorithmPublication.Unavailable();
        }
        await WriteRecord(connection, transaction, "matches", match, insertOnly: true);
        return true;
    });

    public Task FinalizeMatch(MatchCompletion completion) => WriteTransaction(async (connection, transaction) =>
    {
        var match = await ReadMatchForWrite(connection, transaction, completion.Id);
        if (OperationsRecords.ApplyMatchCompletion(match, completion))
        {
            await WriteRecord(connection, transaction, "matches", match);
            if (completion.History is not null)
                await WriteRecord(connection, transaction, "history", completion.History, insertOnly: true);
        }
        return true;
    });

    public Task MarkMatchAcknowledged(string id) => UpdateMatch(id, "acknowledged", JsonValue.Create(true)!);

    public Task SetMatchStopReason(string id, string reason) => UpdateMatch(id, "stopReason", JsonValue.Create(reason)!);

    private Task UpdateMatch(string id, string field, JsonNode value) => WriteTransaction(async (connection, transaction) =>
    {
        var match = await ReadMatchForWrite(connection, transaction, id);
        match[field] = value;
        await WriteRecord(connection, transaction, "matches", match);
        return true;
    });

    private static async Task<JsonObject> ReadMatchForWrite(NpgsqlConnection connection, NpgsqlTransaction transaction, string id)
    {
        await using var command = new NpgsqlCommand($"SELECT payload FROM {Schema}.matches WHERE id = $1", connection, transaction);
        AddParameters(command, id);
        return await ReadOne(command) ?? throw new ServiceFault(404, "대상을 찾을 수 없습니다.");
    }

    private static async Task<JsonObject?> ReadAlgorithmForWrite(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string owner, string id, bool requireActiveUser = false)
    {
        var sql = $"SELECT payload FROM {Schema}.algorithms WHERE owner_id = $1 AND id = $2";
        if (requireActiveUser)
            sql += $" AND EXISTS (SELECT 1 FROM {Schema}.users WHERE id = $1 AND payload->'active' = 'true'::jsonb)";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        AddParameters(command, owner, id);
        return await ReadOne(command);
    }

    private Task<JsonObject?> Lookup(string sql, params object[] parameters) => ReadDatabase(async () =>
    {
        await using var command = database.CreateCommand(sql);
        AddParameters(command, parameters);
        return await ReadOne(command);
    });

    private Task<OperationsList> ReadList(string sql, string owner, OperationsPage? page) => ReadDatabase(async () =>
    {
        await using var command = database.CreateCommand(page is null ? sql : sql + " LIMIT $2 OFFSET $3");
        AddParameters(command, owner);
        if (page is not null) AddParameters(command, page.Limit + 1, page.Offset);
        return OperationsRecords.List(await ReadRecords(command), page);
    });

    private static async Task<List<JsonObject>> ReadRecords(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<JsonObject>();
        while (await reader.ReadAsync()) rows.Add(JsonNode.Parse(reader.GetString(0))!.AsObject());
        return rows;
    }

    private static async Task<JsonObject?> ReadOne(NpgsqlCommand command)
    {
        await using var reader = await command.ExecuteReaderAsync();
        return await reader.ReadAsync() ? JsonNode.Parse(reader.GetString(0))!.AsObject() : null;
    }

    private static async Task<T> ReadDatabase<T>(Func<Task<T>> read)
    {
        try { return await read(); }
        catch (NpgsqlException) { throw Unavailable(); }
        catch (TimeoutException) { throw Unavailable(); }
    }

    private static async Task WriteRecord(NpgsqlConnection connection, NpgsqlTransaction transaction, string collection, JsonObject item, bool insertOnly = false)
    {
        var sql = $"INSERT INTO {Schema}.{collection} (id, payload) VALUES ($1, $2)";
        if (!insertOnly) sql += " ON CONFLICT (id) DO UPDATE SET payload = EXCLUDED.payload";
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        AddParameters(command, item.Text("id"));
        command.Parameters.AddWithValue(collection == "matches" ? NpgsqlDbType.Json : NpgsqlDbType.Jsonb, item.ToJsonString());
        await command.ExecuteNonQueryAsync();
    }

    private static void AddParameters(NpgsqlCommand command, params object[] parameters)
    {
        foreach (var parameter in parameters) command.Parameters.AddWithValue(parameter);
    }
}
