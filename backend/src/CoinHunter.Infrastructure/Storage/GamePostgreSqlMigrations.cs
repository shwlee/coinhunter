using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace CoinHunter.Infrastructure.Storage;

public static class GamePostgreSqlMigrations
{
    internal const string Schema = "coinhunter_games";
    private const string Prefix = "CoinHunter.Games.PostgreSql.";
    private const long MigrationLock = 1129272655;
    private sealed record Migration(int Version, string Sql, string Checksum);
    private static readonly Lazy<Migration[]> Catalog = new(LoadCatalog);
    private static readonly string[] Tables =
    [
        "schema_version", "executions", "execution_participants", "journal_checkpoints", "journal_entries",
        "game_turns", "move_calls", "execution_results", "participant_results", "result_outbox"
    ];

    internal static NpgsqlDataSource Open(string connectionString)
    {
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            if (string.IsNullOrWhiteSpace(builder.Database))
                throw new ArgumentException("Games database required.");
            return NpgsqlDataSource.Create(builder.ConnectionString);
        }
        catch (ArgumentException)
        {
            throw new ServiceFault(503, "ConnectionStrings:Games 연결 문자열과 DB 이름을 확인하세요.", "game_database_config");
        }
    }

    public static async Task<PostgreSqlSchemaStatus> Status(string connectionString, CancellationToken token = default)
    {
        await using var database = Open(connectionString);
        return await Status(database, token);
    }

    internal static async Task<PostgreSqlSchemaStatus> Status(NpgsqlDataSource database, CancellationToken token)
    {
        try
        {
            await using var connection = await database.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            return await ReadStatus(connection, transaction, token);
        }
        catch (NpgsqlException) { throw Unavailable(); }
        catch (TimeoutException) { throw Unavailable(); }
    }

    public static async Task<PostgreSqlSchemaStatus> Apply(string connectionString, CancellationToken token = default)
    {
        try
        {
            await using var database = Open(connectionString);
            await using var connection = await database.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            await using (var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", connection, transaction))
            {
                command.Parameters.AddWithValue(MigrationLock);
                await command.ExecuteNonQueryAsync(token);
            }
            var status = await ReadStatus(connection, transaction, token);
            foreach (var migration in Catalog.Value.Skip(status.CurrentVersion))
            {
                await using (var sql = new NpgsqlCommand(migration.Sql, connection, transaction))
                    await sql.ExecuteNonQueryAsync(token);
                await using var record = new NpgsqlCommand(
                    $"INSERT INTO {Schema}.schema_version(version, checksum) VALUES ($1,$2)", connection, transaction);
                record.Parameters.AddWithValue(migration.Version);
                record.Parameters.AddWithValue(migration.Checksum);
                await record.ExecuteNonQueryAsync(token);
            }
            status = await ReadStatus(connection, transaction, token);
            if (!status.IsCurrent) throw InvalidSchema();
            await transaction.CommitAsync(token);
            return status;
        }
        catch (NpgsqlException) { throw Unavailable(); }
        catch (TimeoutException) { throw Unavailable(); }
    }

    private static async Task<PostgreSqlSchemaStatus> ReadStatus(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        await using (var check = new NpgsqlCommand(
            $"SELECT to_regnamespace('coinhunter_operations') IS NOT NULL, to_regnamespace('{Schema}') IS NOT NULL, to_regclass('{Schema}.schema_version') IS NOT NULL",
            connection, transaction))
        {
            await using var reader = await check.ExecuteReaderAsync(token);
            await reader.ReadAsync(token);
            if (reader.GetBoolean(0))
                throw new ServiceFault(503, "게임 DB는 운영 DB와 다른 PostgreSQL 데이터베이스를 지정해야 합니다.", "game_database_config");
            if (!reader.GetBoolean(1)) return new(0, Catalog.Value.Length, false);
            if (!reader.GetBoolean(2)) throw InvalidSchema();
        }
        int count = 0;
        await using (var command = new NpgsqlCommand(
            $"SELECT version, checksum FROM {Schema}.schema_version ORDER BY version", connection, transaction))
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                if (count >= Catalog.Value.Length || reader.GetInt32(0) != count + 1 ||
                    reader.GetString(1) != Catalog.Value[count].Checksum)
                    throw InvalidSchema();
                count++;
            }
        }
        if (count == 0) throw InvalidSchema();
        if (count == Catalog.Value.Length)
        {
            await using var tables = new NpgsqlCommand(
                "SELECT count(*) FROM unnest($1::text[]) AS names(name) WHERE to_regclass($2 || '.' || name) IS NOT NULL",
                connection, transaction);
            tables.Parameters.AddWithValue(Tables);
            tables.Parameters.AddWithValue(Schema);
            if (Convert.ToInt32(await tables.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) != Tables.Length)
                throw InvalidSchema();
            await using var shape = new NpgsqlCommand($"""
                SELECT NOT EXISTS(
                    SELECT FROM (VALUES
                        ('executions','execution_id','uuid'),('executions','request','jsonb'),
                        ('executions','environment','jsonb'),('executions','random_seed','text'),('executions','ingestion','jsonb'),
                        ('execution_participants','run_id','uuid'),('execution_participants','source_key','uuid'),
                        ('execution_participants','artifact_id','uuid'),
                        ('journal_checkpoints','last_seq','bigint'),('journal_entries','digest','text'),
                        ('game_turns','turn','integer'),('game_turns','score_delta','integer'),
                        ('move_calls','call_id','bigint'),('move_calls','elapsed_ns','bigint'),('move_calls','invoked','boolean'),
                        ('execution_results','result_version','integer'),('execution_results','result','jsonb'),
                        ('participant_results','total_ns','bigint'),('result_outbox','notification_id','uuid')
                    ) AS expected(table_name,column_name,data_type)
                    WHERE NOT EXISTS (
                        SELECT FROM information_schema.columns c WHERE c.table_schema='{Schema}' AND
                        c.table_name=expected.table_name AND c.column_name=expected.column_name AND c.data_type=expected.data_type
                    )
                ) AND (SELECT count(*) FROM information_schema.table_constraints
                    WHERE table_schema='{Schema}' AND constraint_type='PRIMARY KEY' AND table_name=ANY($1))=$2
                """, connection, transaction);
            shape.Parameters.AddWithValue(Tables);
            shape.Parameters.AddWithValue(Tables.Length);
            if (!Equals(await shape.ExecuteScalarAsync(token), true)) throw InvalidSchema();
        }
        return new(count, Catalog.Value.Length, false);
    }

    private static Migration[] LoadCatalog()
    {
        var assembly = typeof(GamePostgreSqlMigrations).Assembly;
        var result = assembly.GetManifestResourceNames().Where(name => name.StartsWith(Prefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).Select(name =>
            {
                var version = int.Parse(name[Prefix.Length..^4], CultureInfo.InvariantCulture);
                using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
                var sql = reader.ReadToEnd().Replace("\r\n", "\n");
                return new Migration(version, sql, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql))).ToLowerInvariant());
            }).ToArray();
        if (result.Length == 0 || result.Where((item, index) => item.Version != index + 1).Any())
            throw new InvalidOperationException("Invalid game migration catalog.");
        return result;
    }

    internal static ServiceFault Unavailable() => new(503, "게임 DB 연결 또는 저장을 확인할 수 없습니다.", "game_database_unavailable");
    private static ServiceFault InvalidSchema() => new(503, "게임 DB 스키마 또는 적용 이력이 현재 빌드와 일치하지 않습니다.", "game_database_schema");
}
