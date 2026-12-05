using System.Data;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace CoinHunter.Infrastructure.Storage;

public sealed class PostgreSqlAccountStore : IAccountStore, IDisposable
{
    private const string Schema = "coinhunter_operations";
    private const int SchemaVersion = 1;
    private const long WriterLock = 1129272654;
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

    public static async Task Initialize(string connectionString)
    {
        try
        {
            using var script = typeof(PostgreSqlAccountStore).Assembly.GetManifestResourceStream("CoinHunter.Operations.PostgreSql.001.sql")
                ?? throw new InvalidOperationException("Operations database schema resource is missing.");
            using var reader = new StreamReader(script);
            await using var database = OpenDataSource(connectionString);
            await using var connection = await database.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            await AcquireWriterLock(connection, transaction);
            await using var command = new NpgsqlCommand(await reader.ReadToEndAsync(), connection, transaction);
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }
        catch (NpgsqlException) { throw Unavailable(); }
        catch (TimeoutException) { throw Unavailable(); }
    }

    public async Task VerifySchema(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var command = database.CreateCommand($"SELECT max(version) FROM {Schema}.schema_version");
            if (!Equals(await command.ExecuteScalarAsync(cancellationToken), SchemaVersion))
                throw SchemaUnavailable();
        }
        catch (PostgresException error) when (error.SqlState is PostgresErrorCodes.UndefinedTable or PostgresErrorCodes.InvalidSchemaName)
        {
            throw SchemaUnavailable();
        }
        catch (NpgsqlException) { throw Unavailable(); }
        catch (TimeoutException) { throw Unavailable(); }
    }

    public Task<T> Read<T>(Func<JsonObject, T> read) => Read(read, Collections);

    public async Task<T> Read<T>(Func<JsonObject, T> read, params string[] collections)
    {
        try
        {
            await using var connection = await database.OpenConnectionAsync();
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead);
            var data = await Load(connection, transaction, SelectCollections(collections));
            return read(data);
        }
        catch (NpgsqlException) { throw Unavailable(); }
        catch (TimeoutException) { throw Unavailable(); }
    }

    public Task<T> Change<T>(Func<JsonObject, Task<T>> change) => Change(change, Collections);

    public async Task<T> Change<T>(Func<JsonObject, Task<T>> change, params string[] collections)
    {
        try
        {
            await using var connection = await database.OpenConnectionAsync();
            // Take the lock before reading so the next writer observes the preceding commit.
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await AcquireWriterLock(connection, transaction);
            var selected = SelectCollections(collections);
            var original = await Load(connection, transaction, selected);
            var updated = original.CloneObject();
            var result = await change(updated);
            if (updated.Any(entry => !selected.Contains(entry.Key)))
                throw new InvalidOperationException("Operations transaction accessed an unselected collection.");
            await WriteChanges(connection, transaction, original, updated, selected);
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

    public async Task<JsonObject[]> PendingMatches()
    {
        try
        {
            await using var command = database.CreateCommand($"""
                SELECT payload FROM {Schema}.matches
                WHERE payload->>'completed' IS DISTINCT FROM 'true' OR payload->>'acknowledged' IS DISTINCT FROM 'true'
                ORDER BY ordinal
                """);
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

    private static async Task AcquireWriterLock(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", connection, transaction);
        command.Parameters.AddWithValue(WriterLock);
        await command.ExecuteNonQueryAsync();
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

    private static ServiceFault SchemaUnavailable() =>
        new(503, "PostgreSQL 스키마 버전을 확인하세요. 최초 설정은 maintenance initialize-postgres로 실행하세요.", "operations_database_schema");

    private static ServiceFault Unavailable() =>
        new(503, "운영 데이터베이스 요청을 완료하지 못했습니다. PostgreSQL 연결과 권한을 확인하세요.", "operations_database_unavailable");

    public void Dispose()
    {
        database.Dispose();
        lease.Dispose();
    }
}
