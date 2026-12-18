using System.Data;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace CoinHunter.Infrastructure.Storage;

public sealed partial class PostgreSqlAccountStore : IAccountStore, IDisposable
{
    private const string Schema = PostgreSqlMigrations.Schema;
    private static readonly string[] Collections = ["users", "identities", "algorithms", "matches", "history"];
    private readonly NpgsqlDataSource database;
    private readonly FileStorageLease lease;

    public PostgreSqlAccountStore(StorageSettings settings, string connectionString)
    {
        var dataSource = OpenDataSource(connectionString);
        try { lease = new FileStorageLease(settings); }
        catch { dataSource.Dispose(); throw; }
        database = dataSource;
    }

    private static NpgsqlDataSource OpenDataSource(string connectionString)
    {
        try
        {
            return NpgsqlDataSource.Create(connectionString);
        }
        catch (ArgumentException)
        {
            throw new ServiceFault(503, "ConnectionStrings:Operations 연결 문자열 형식을 확인하세요.", "operations_database_config");
        }
    }

    public static Task<PostgreSqlSchemaStatus> GetSchemaStatus(string connectionString) =>
        RunSchemaOperation(connectionString, database => PostgreSqlMigrations.Status(database, CancellationToken.None));

    public static Task<PostgreSqlSchemaStatus> Migrate(string connectionString) =>
        RunSchemaOperation(connectionString, PostgreSqlMigrations.Apply);

    private static async Task<PostgreSqlSchemaStatus> RunSchemaOperation(
        string connectionString, Func<NpgsqlDataSource, Task<PostgreSqlSchemaStatus>> operation)
    {
        try
        {
            await using var database = OpenDataSource(connectionString);
            return await operation(database);
        }
        catch (NpgsqlException) { throw Unavailable(); }
        catch (TimeoutException) { throw Unavailable(); }
    }

    public async Task VerifySchema(CancellationToken cancellationToken = default)
    {
        try
        {
            var status = await PostgreSqlMigrations.Status(database, cancellationToken);
            if (!status.IsCurrent)
                throw new ServiceFault(503,
                    $"운영 DB 스키마가 v{status.CurrentVersion}입니다. maintenance migrate-postgres로 v{status.TargetVersion}까지 적용하세요.",
                    "operations_database_schema");
        }
        catch (NpgsqlException) { throw Unavailable(); }
        catch (TimeoutException) { throw Unavailable(); }
    }

    public Task<T> Read<T>(Func<JsonObject, T> read) => Read(read, Collections);

    public Task<T> Read<T>(Func<JsonObject, T> read, params string[] collections) =>
        ReadTransaction(async (connection, transaction) => read(await Load(connection, transaction, SelectCollections(collections))));

    internal async Task<T> ReadTransaction<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> read)
    {
        try
        {
            await using var connection = await database.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            return await read(connection, transaction);
        }
        catch (NpgsqlException) { throw Unavailable(); }
        catch (TimeoutException) { throw Unavailable(); }
    }

    public Task<T> Change<T>(Func<JsonObject, Task<T>> change) => Change(change, Collections);

    public Task<T> Change<T>(Func<JsonObject, Task<T>> change, params string[] collections) =>
        WriteTransaction(async (connection, transaction) =>
        {
            var selected = SelectCollections(collections);
            var original = await Load(connection, transaction, selected);
            var updated = original.CloneObject();
            var result = await change(updated);
            if (updated.Any(entry => !selected.Contains(entry.Key)))
                throw new InvalidOperationException("Operations transaction accessed an unselected collection.");
            await WriteChanges(connection, transaction, original, updated, selected);
            return result;
        });

    internal async Task<T> WriteTransaction<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> write)
    {
        try
        {
            await using var connection = await database.OpenConnectionAsync();
            // Take the lock before reading so the next writer observes the preceding commit.
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await PostgreSqlMigrations.AcquireWriterLock(connection, transaction);
            var result = await write(connection, transaction);
            try { await transaction.CommitAsync(); }
            catch (Exception error) when (error is NpgsqlException and not PostgresException or TimeoutException)
            {
                throw new ServiceFault(503, "저장 완료 여부를 확인할 수 없습니다. 목록을 새로고침한 뒤 다시 확인하세요.", ServiceFault.StorageCommitUncertain);
            }
            return result;
        }
        catch (NpgsqlException) { throw Unavailable(); }
        catch (TimeoutException) { throw Unavailable(); }
    }

    public async Task<JsonObject[]> PendingMatches(string? owner = null)
    {
        try
        {
            var ownerFilter = owner is null ? "" : " AND payload->>'owner' = $1";
            await using var command = database.CreateCommand($"""
                SELECT payload FROM {Schema}.matches
                WHERE (payload->>'completed' IS DISTINCT FROM 'true' OR payload->>'acknowledged' IS DISTINCT FROM 'true'){ownerFilter}
                ORDER BY ordinal
                """);
            if (owner is not null) AddParameters(command, owner);
            await using var reader = await command.ExecuteReaderAsync();
            var results = new List<JsonObject>();
            while (await reader.ReadAsync())
                results.Add(JsonNode.Parse(reader.GetString(0))!.AsObject());
            return results.ToArray();
        }
        catch (NpgsqlException) { throw Unavailable(); }
        catch (TimeoutException) { throw Unavailable(); }
    }

    private static string[] SelectCollections(string[] requested)
    {
        var selected = Collections.Where(requested.Contains).ToArray();
        if (selected.Length != requested.Length || selected.Length == 0)
            throw new ArgumentException("Expected distinct operations collection names.", nameof(requested));
        return selected;
    }

    private static async Task<JsonObject> Load(NpgsqlConnection connection, NpgsqlTransaction transaction, string[] collections)
    {
        var data = new JsonObject();
        await using var batch = new NpgsqlBatch(connection, transaction);
        foreach (var collection in collections)
            batch.BatchCommands.Add(new NpgsqlBatchCommand($"SELECT payload FROM {Schema}.{collection} ORDER BY ordinal"));

        await using var reader = await batch.ExecuteReaderAsync();
        foreach (var collection in collections)
        {
            var rows = new JsonArray();
            while (await reader.ReadAsync())
                rows.Add(JsonNode.Parse(reader.GetString(0)));
            data[collection] = rows;
            await reader.NextResultAsync();
        }
        return data;
    }

    private static async Task WriteChanges(NpgsqlConnection connection, NpgsqlTransaction transaction, JsonObject original, JsonObject updated, string[] collections)
    {
        await using var batch = new NpgsqlBatch(connection, transaction);
        var removed = new List<NpgsqlBatchCommand>();
        foreach (var collection in collections)
        {
            var previous = JsonData.Array(original, collection).OfType<JsonObject>().ToDictionary(row => RowKey(collection, row));
            var current = JsonData.Array(updated, collection).OfType<JsonObject>().ToDictionary(row => RowKey(collection, row));
            foreach (var (key, row) in current)
            {
                if (previous.TryGetValue(key, out var old) && JsonNode.DeepEquals(old, row)) continue;
                var command = new NpgsqlBatchCommand($"""
                    INSERT INTO {Schema}.{collection} (id, payload) VALUES ($1, $2)
                    ON CONFLICT (id) DO UPDATE SET payload = EXCLUDED.payload
                    """);
                command.Parameters.AddWithValue(key);
                command.Parameters.AddWithValue(collection == "matches" ? NpgsqlDbType.Json : NpgsqlDbType.Jsonb, row.ToJsonString());
                batch.BatchCommands.Add(command);
            }
            foreach (var key in previous.Keys.Except(current.Keys))
            {
                var command = new NpgsqlBatchCommand($"DELETE FROM {Schema}.{collection} WHERE id = $1");
                command.Parameters.AddWithValue(key);
                removed.Add(command);
            }
        }
        // Delete children before parents.
        removed.Reverse();
        foreach (var command in removed) batch.BatchCommands.Add(command);
        if (batch.BatchCommands.Count > 0) await batch.ExecuteNonQueryAsync();
    }

    private static string RowKey(string collection, JsonObject row) =>
        collection == "identities" ? row.Text("provider") + ":" + row.Text("subject") : row.Text("id");

    private static ServiceFault Unavailable() =>
        new(503, "운영 데이터베이스 요청을 완료하지 못했습니다. PostgreSQL 연결과 권한을 확인하세요.", "operations_database_unavailable");

    public void Dispose()
    {
        database.Dispose();
        lease.Dispose();
    }
}
