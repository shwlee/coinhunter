using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace CoinHunter.Infrastructure.Storage;

public sealed record PostgreSqlSchemaStatus(int CurrentVersion, int TargetVersion, bool LegacyBaseline)
{
    public bool IsCurrent => CurrentVersion == TargetVersion && !LegacyBaseline;
}

internal static class PostgreSqlMigrations
{
    internal const string Schema = "coinhunter_operations";
    private const string ResourcePrefix = "CoinHunter.Operations.PostgreSql.";
    private const long WriterLock = 1129272654;
    private sealed record Migration(int Version, string Sql, string Checksum);
    private sealed record Applied(int Version, string? Checksum);
    private static readonly Lazy<Migration[]> Catalog = new(LoadCatalog);

    public static async Task<PostgreSqlSchemaStatus> Status(NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        var status = CheckHistory(await ReadHistory(connection, transaction, cancellationToken));
        if (status.IsCurrent)
        {
            await ValidateBaseline(connection, transaction, cancellationToken);
            await ValidateMapSchema(connection, transaction, cancellationToken);
            await ValidateAlgorithmIndex(connection, transaction, cancellationToken);
            await ValidateTournamentSchema(connection, transaction, status.CurrentVersion, cancellationToken);
        }
        else if (status.CurrentVersion >= 7)
            await ValidateTournamentSchema(connection, transaction, status.CurrentVersion, cancellationToken);
        return status;
    }

    public static async Task<PostgreSqlSchemaStatus> Apply(NpgsqlDataSource database)
    {
        await using var connection = await database.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await AcquireWriterLock(connection, transaction);
        var status = CheckHistory(await ReadHistory(connection, transaction, CancellationToken.None));
        if (status.CurrentVersion > 0) await ValidateBaseline(connection, transaction);
        if (status.CurrentVersion >= 7) await ValidateTournamentSchema(connection, transaction, status.CurrentVersion);
        if (status.IsCurrent)
        {
            await ValidateMapSchema(connection, transaction);
            await ValidateAlgorithmIndex(connection, transaction);
            return status;
        }

        var baseline = Catalog.Value[0];
        if (status.CurrentVersion == 0)
        {
            await ExecuteMigration(connection, transaction, baseline);
            await RecordBaseline(connection, transaction, baseline, legacy: false);
        }
        else if (status.LegacyBaseline)
        {
            await RecordBaseline(connection, transaction, baseline, legacy: true);
        }

        foreach (var migration in Catalog.Value.Skip(Math.Max(1, status.CurrentVersion)))
        {
            await ExecuteMigration(connection, transaction, migration);
            await using var record = new NpgsqlCommand($"""
                INSERT INTO {Schema}.schema_version (version, checksum, applied_at)
                VALUES ($1, $2, CURRENT_TIMESTAMP)
                """, connection, transaction);
            record.Parameters.AddWithValue(migration.Version);
            record.Parameters.AddWithValue(migration.Checksum);
            await record.ExecuteNonQueryAsync();
        }

        var updated = CheckHistory(await ReadHistory(connection, transaction, CancellationToken.None));
        if (!updated.IsCurrent) throw InvalidHistory("스키마 변경 후 적용 이력이 일치하지 않습니다.");
        await ValidateMapSchema(connection, transaction);
        await ValidateAlgorithmIndex(connection, transaction);
        await ValidateTournamentSchema(connection, transaction, updated.CurrentVersion);
        await transaction.CommitAsync();
        return updated;
    }

    internal static async Task AcquireWriterLock(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock($1)", connection, transaction);
        command.Parameters.AddWithValue(WriterLock);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<Applied[]> ReadHistory(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var locate = new NpgsqlCommand($"""
            SELECT to_regclass('{Schema}.schema_version') IS NOT NULL,
                   EXISTS (SELECT FROM pg_catalog.pg_class AS r
                           JOIN pg_catalog.pg_namespace AS n ON n.oid = r.relnamespace
                           WHERE n.nspname = '{Schema}')
            """, connection, transaction);
        await using (var location = await locate.ExecuteReaderAsync(cancellationToken))
        {
            await location.ReadAsync(cancellationToken);
            if (!location.GetBoolean(0))
            {
                if (location.GetBoolean(1)) throw InvalidHistory("스키마 객체는 있지만 적용 이력 테이블이 없습니다.");
                return [];
            }
        }

        // The v1 table contains only the version column.
        await using var command = new NpgsqlCommand($"""
            SELECT version, to_jsonb(marker)->>'checksum'
            FROM {Schema}.schema_version AS marker ORDER BY version
            """, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<Applied>();
        while (await reader.ReadAsync(cancellationToken))
            rows.Add(new Applied(reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        if (rows.Count == 0) throw InvalidHistory("스키마 적용 이력 테이블이 비어 있습니다.");
        return rows.ToArray();
    }

    private static PostgreSqlSchemaStatus CheckHistory(Applied[] rows)
    {
        var catalog = Catalog.Value;
        var target = catalog[^1].Version;
        if (rows.Length == 0) return new(0, target, false);
        if (rows is [{ Version: 1, Checksum: null }]) return new(1, target, true);

        for (var index = 0; index < rows.Length; index++)
        {
            var row = rows[index];
            if (row.Version > target)
                throw InvalidHistory($"DB 스키마 v{row.Version}에는 이 앱보다 최신 빌드가 필요합니다.");
            if (row.Version != index + 1)
                throw InvalidHistory("스키마 적용 이력에 누락된 버전이 있습니다.");
            if (!string.Equals(row.Checksum, catalog[index].Checksum, StringComparison.Ordinal))
                throw InvalidHistory($"스키마 v{row.Version}의 SQL 체크섬이 적용 이력과 일치하지 않습니다.");
        }
        return new(rows[^1].Version, target, false);
    }

    private static async Task ValidateBaseline(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT NOT EXISTS (
                SELECT 1
                FROM (
                    SELECT table_name, column_name, data_type
                    FROM (VALUES ('users'), ('identities'), ('algorithms'), ('matches'), ('history')) AS tables(table_name)
                    CROSS JOIN LATERAL (
                        VALUES ('id', 'text'), ('ordinal', 'bigint'),
                               ('payload', CASE WHEN table_name = 'matches' THEN 'json' ELSE 'jsonb' END)
                    ) AS fields(column_name, data_type)
                    UNION ALL
                    VALUES ('identities', 'user_id', 'text'), ('algorithms', 'owner_id', 'text'), ('history', 'owner_id', 'text')
                ) AS expected
                WHERE NOT EXISTS (
                    SELECT FROM information_schema.columns AS existing
                    WHERE existing.table_schema = '{Schema}' AND existing.table_name = expected.table_name
                    AND existing.column_name = expected.column_name AND existing.data_type = expected.data_type
                    AND existing.is_nullable = 'NO'
                    AND (expected.column_name <> 'ordinal' OR existing.identity_generation = 'ALWAYS')
                    AND (expected.column_name <> 'user_id' OR existing.generation_expression = '(payload ->> ''userId''::text)')
                    AND (expected.column_name <> 'owner_id' OR existing.generation_expression = '(payload ->> ''ownerId''::text)')
                )
            )
            """, connection, transaction);
        if (!Equals(await command.ExecuteScalarAsync(cancellationToken), true))
            throw InvalidHistory("DB의 테이블 또는 열 형식이 기존 v1 스키마와 일치하지 않습니다.");

        await using var constraints = new NpgsqlCommand($"""
            WITH expected_primary (table_name, column_name) AS (
                VALUES ('schema_version', 'version'), ('users', 'id'), ('identities', 'id'),
                       ('algorithms', 'id'), ('matches', 'id'), ('history', 'id')
            ), expected_foreign (table_name, column_name) AS (
                VALUES ('identities', 'user_id'), ('algorithms', 'owner_id'), ('history', 'owner_id')
            ), expected_unique (table_name, first_key, second_key) AS (
                VALUES ('identities', 'user_id', '(payload ->> ''provider''::text)'),
                       ('matches', '(payload ->> ''owner''::text)', '(payload ->> ''requestKey''::text)')
            ), relations AS (
                SELECT r.oid, r.relname FROM pg_catalog.pg_class AS r
                JOIN pg_catalog.pg_namespace AS n ON n.oid = r.relnamespace
                WHERE n.nspname = '{Schema}' AND r.relkind = 'r'
            )
            SELECT COALESCE((
                SELECT format('%s.%s (PRIMARY KEY)', e.table_name, e.column_name)
                FROM expected_primary AS e WHERE NOT EXISTS (
                    SELECT 1 FROM relations AS r JOIN pg_catalog.pg_constraint AS c ON c.conrelid = r.oid
                    JOIN pg_catalog.pg_attribute AS a ON a.attrelid = r.oid AND a.attname = e.column_name
                    WHERE r.relname = e.table_name AND c.contype = 'p' AND c.conkey = ARRAY[a.attnum]
                    AND c.convalidated AND NOT c.condeferrable
                )
                UNION ALL
                SELECT format('%s.%s (FOREIGN KEY)', e.table_name, e.column_name)
                FROM expected_foreign AS e WHERE NOT EXISTS (
                    SELECT 1 FROM relations AS r JOIN pg_catalog.pg_constraint AS c ON c.conrelid = r.oid
                    JOIN pg_catalog.pg_attribute AS a ON a.attrelid = r.oid AND a.attname = e.column_name
                    JOIN relations AS u ON u.oid = c.confrelid AND u.relname = 'users'
                    JOIN pg_catalog.pg_attribute AS uid ON uid.attrelid = u.oid AND uid.attname = 'id'
                    WHERE r.relname = e.table_name AND c.contype = 'f' AND c.conkey = ARRAY[a.attnum]
                    AND c.confkey = ARRAY[uid.attnum] AND c.convalidated AND NOT c.condeferrable
                    AND c.confdeltype = 'a' AND c.confupdtype = 'a'
                )
                UNION ALL
                SELECT format('%s (UNIQUE INDEX)', e.table_name)
                FROM expected_unique AS e WHERE NOT EXISTS (
                    SELECT 1 FROM relations AS r JOIN pg_catalog.pg_index AS i ON i.indrelid = r.oid
                    WHERE r.relname = e.table_name AND i.indisunique AND i.indisvalid AND i.indisready
                    AND i.indimmediate AND i.indpred IS NULL AND i.indnkeyatts = 2
                    AND pg_catalog.pg_get_indexdef(i.indexrelid, 1, true) = e.first_key
                    AND pg_catalog.pg_get_indexdef(i.indexrelid, 2, true) = e.second_key
                )
                LIMIT 1
            ), '')
            """, connection, transaction);
        if (await constraints.ExecuteScalarAsync(cancellationToken) is string missing && missing.Length > 0)
            throw InvalidHistory($"DB에 기존 v1 스키마의 필수 제약이 없습니다. {missing}");
    }

    private static async Task ValidateMapSchema(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"""
            WITH expected_columns (table_name, column_name, data_type, is_nullable) AS (
                VALUES ('maps', 'id', 'text', 'NO'), ('maps', 'draft_revision', 'integer', 'NO'),
                       ('maps', 'published_revision', 'integer', 'YES'), ('maps', 'enabled', 'boolean', 'NO'),
                       ('maps', 'sort_order', 'integer', 'NO'), ('map_revisions', 'map_id', 'text', 'NO'),
                       ('map_revisions', 'revision', 'integer', 'NO'), ('map_revisions', 'document', 'jsonb', 'NO'),
                       ('map_display_order', 'singleton', 'boolean', 'NO'), ('map_display_order', 'ids', 'text[]', 'NO')
            ), expected_constraints (table_name, constraint_name, key_columns, referenced_table, referenced_columns, deferred) AS (
                VALUES ('maps', 'maps_pkey', ARRAY['id'], NULL, NULL, false),
                       ('maps', 'maps_draft_revision_fkey', ARRAY['id','draft_revision'], 'map_revisions', ARRAY['map_id','revision'], true),
                       ('maps', 'maps_published_revision_fkey', ARRAY['id','published_revision'], 'map_revisions', ARRAY['map_id','revision'], true),
                       ('map_revisions', 'map_revisions_pkey', ARRAY['map_id','revision'], NULL, NULL, false),
                       ('map_revisions', 'map_revisions_map_id_fkey', ARRAY['map_id'], 'maps', ARRAY['id'], false),
                       ('map_display_order', 'map_display_order_pkey', ARRAY['singleton'], NULL, NULL, false)
            )
            SELECT COALESCE((
                SELECT format('%s.%s', e.table_name, e.column_name)
                FROM expected_columns AS e WHERE NOT EXISTS (
                    SELECT 1 FROM information_schema.columns AS c
                    WHERE c.table_schema = '{Schema}' AND c.table_name = e.table_name AND c.column_name = e.column_name
                    AND (CASE WHEN c.data_type = 'ARRAY' AND c.udt_name = '_text' THEN 'text[]' ELSE c.data_type END) = e.data_type
                    AND c.is_nullable = e.is_nullable
                )
                UNION ALL
                SELECT format('%s.%s', e.table_name, e.constraint_name)
                FROM expected_constraints AS e WHERE NOT EXISTS (
                    SELECT 1 FROM pg_catalog.pg_constraint AS c
                    WHERE c.conrelid = to_regclass(format('%I.%I', '{Schema}', e.table_name))
                    AND c.conname = e.constraint_name AND c.convalidated
                    AND c.condeferrable = e.deferred AND c.condeferred = e.deferred
                    AND e.key_columns = ARRAY(
                        SELECT a.attname::text FROM unnest(c.conkey) WITH ORDINALITY AS k(number, position)
                        JOIN pg_catalog.pg_attribute AS a ON a.attrelid = c.conrelid AND a.attnum = k.number
                        ORDER BY k.position
                    )
                    AND (e.referenced_table IS NULL AND c.contype = 'p' OR
                        e.referenced_table IS NOT NULL AND c.contype = 'f' AND c.confrelid =
                            to_regclass(format('%I.%I', '{Schema}', COALESCE(e.referenced_table, e.table_name)))
                        AND c.confdeltype = 'a' AND c.confupdtype = 'a' AND e.referenced_columns = ARRAY(
                            SELECT a.attname::text FROM unnest(c.confkey) WITH ORDINALITY AS k(number, position)
                            JOIN pg_catalog.pg_attribute AS a ON a.attrelid = c.confrelid AND a.attnum = k.number
                            ORDER BY k.position
                        ))
                )
                LIMIT 1
            ), '')
            """, connection, transaction);
        if (await command.ExecuteScalarAsync(cancellationToken) is string missing && missing.Length > 0)
            throw InvalidHistory($"DB에 맵 저장 필수 구조가 없습니다. {missing}");
    }

    private static async Task ValidateAlgorithmIndex(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (
                SELECT 1 FROM pg_catalog.pg_index AS i
                WHERE i.indexrelid = to_regclass('{Schema}.algorithms_active_owner_ordinal')
                AND i.indrelid = to_regclass('{Schema}.algorithms')
                AND i.indisvalid AND i.indisready AND i.indnkeyatts = 2
                AND pg_catalog.pg_get_indexdef(i.indexrelid, 1, true) = 'owner_id'
                AND pg_catalog.pg_get_indexdef(i.indexrelid, 2, true) = 'ordinal'
                AND pg_catalog.pg_get_expr(i.indpred, i.indrelid) = '((payload ->> ''deletedAt''::text) IS NULL)'
            ) AND EXISTS (
                SELECT 1 FROM pg_catalog.pg_index AS i
                WHERE i.indexrelid = to_regclass('{Schema}.algorithms_active_publication_id')
                AND i.indrelid = to_regclass('{Schema}.algorithms')
                AND i.indisvalid AND i.indisready AND i.indisunique AND i.indnkeyatts = 1
                AND pg_catalog.pg_get_indexdef(i.indexrelid, 1, true) = '((payload -> ''publication''::text) ->> ''id''::text)'
                AND pg_catalog.pg_get_expr(i.indpred, i.indrelid) =
                    '(((payload ->> ''deletedAt''::text) IS NULL) AND (((payload -> ''publication''::text) ->> ''id''::text) IS NOT NULL))'
            )
            """, connection, transaction);
        if (!Equals(await command.ExecuteScalarAsync(cancellationToken), true))
            throw InvalidHistory("DB에 활성 알고리즘 또는 대결 등록 인덱스가 없습니다.");
    }

    private static async Task ValidateTournamentSchema(NpgsqlConnection connection, NpgsqlTransaction transaction,
        int version, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand($"""
            WITH expected_columns(table_name,column_name,data_type,nullable,since) AS (VALUES
                ('tournaments','id','uuid','NO',7),('tournaments','revision','bigint','NO',7),('tournaments','payload','jsonb','NO',7),
                ('tournament_execution_refs','execution_id','uuid','NO',7),('tournament_execution_refs','tournament_id','uuid','NO',7),
                ('tournament_execution_refs','fixture_id','uuid','NO',7),('tournament_execution_refs','attempt_number','integer','NO',7),
                ('tournament_execution_refs','purpose','text','NO',7),('tournament_execution_refs','state','text','NO',7),
                ('tournament_execution_refs','reserved_at','timestamp with time zone','NO',7),('tournament_execution_refs','retry_after','timestamp with time zone','YES',7),
                ('tournament_execution_refs','finalization_pending','boolean','NO',8),
                ('tournament_notice_receipts','notification_id','uuid','NO',7),('tournament_notice_receipts','execution_id','uuid','NO',7),
                ('tournament_notice_receipts','result_version','integer','NO',7),('tournament_notice_receipts','disposition','text','NO',7),
                ('tournament_home_banner','singleton','boolean','NO',9),('tournament_home_banner','tournament_id','uuid','NO',9),
                ('tournament_home_banner','payload','jsonb','NO',9),
                ('tournament_submission_aliases','tournament_id','uuid','NO',10),('tournament_submission_aliases','user_id','uuid','NO',10),
                ('tournament_submission_aliases','request_id','uuid','NO',10),('tournament_submission_aliases','submission_id','uuid','NO',10),
                ('tournament_submission_history','tournament_id','uuid','NO',11),('tournament_submission_history','user_id','uuid','NO',11),
                ('tournament_submission_history','request_id','uuid','NO',11),('tournament_submission_history','submission_id','uuid','NO',11),
                ('tournament_submission_history','payload','jsonb','NO',11)
            ), expected_keys(table_name,kind,columns,ref_table,ref_columns) AS (VALUES
                ('tournaments','p',ARRAY['id'],NULL::text,NULL::text[]),
                ('tournament_execution_refs','p',ARRAY['execution_id'],NULL,NULL),
                ('tournament_execution_refs','u',ARRAY['tournament_id','fixture_id','attempt_number'],NULL,NULL),
                ('tournament_execution_refs','f',ARRAY['tournament_id'],'tournaments',ARRAY['id']),
                ('tournament_notice_receipts','p',ARRAY['notification_id'],NULL,NULL),
                ('tournament_notice_receipts','u',ARRAY['execution_id','result_version'],NULL,NULL),
                ('tournament_notice_receipts','f',ARRAY['execution_id'],'tournament_execution_refs',ARRAY['execution_id']),
                ('tournament_home_banner','p',ARRAY['singleton'],NULL,NULL),
                ('tournament_home_banner','f',ARRAY['tournament_id'],'tournaments',ARRAY['id']),
                ('tournament_submission_aliases','p',ARRAY['tournament_id','user_id','request_id'],NULL,NULL),
                ('tournament_submission_aliases','f',ARRAY['tournament_id'],'tournaments',ARRAY['id']),
                ('tournament_submission_history','p',ARRAY['tournament_id','user_id','request_id'],NULL,NULL),
                ('tournament_submission_history','u',ARRAY['tournament_id','user_id','submission_id'],NULL,NULL),
                ('tournament_submission_history','f',ARRAY['tournament_id'],'tournaments',ARRAY['id']),
                ('tournament_submission_aliases','f',ARRAY['tournament_id','user_id','submission_id'],
                    'tournament_submission_history',ARRAY['tournament_id','user_id','submission_id'])
            ), expected_checks(table_name,expression) AS (VALUES
                ('tournaments','(revision > 0)'),('tournament_execution_refs','(attempt_number > 0)'),
                ('tournament_execution_refs','(purpose = ANY (ARRAY[''official''::text, ''test''::text]))'),
                ('tournament_notice_receipts','(result_version > 0)'),('tournament_home_banner','singleton')
            ), expected_indexes(name,predicate,since) AS (VALUES
                ('tournament_pending_executions','(state = ANY (ARRAY[''reserved''::text, ''prepared''::text, ''running''::text, ''awaiting-records''::text, ''cancelling''::text]))',7),
                ('tournament_pending_finalization','finalization_pending',8)
            )
            SELECT NOT EXISTS (SELECT FROM expected_columns e WHERE e.since<=$1 AND NOT EXISTS (
                SELECT FROM information_schema.columns c WHERE c.table_schema='{Schema}' AND c.table_name=e.table_name
                    AND c.column_name=e.column_name AND c.data_type=e.data_type AND c.is_nullable=e.nullable
            )) AND NOT EXISTS (SELECT FROM expected_keys e WHERE (e.table_name<>'tournament_home_banner' OR $1>=9)
                AND (e.table_name<>'tournament_submission_aliases' OR $1>=10)
                AND (e.table_name<>'tournament_submission_history' AND e.ref_table IS DISTINCT FROM 'tournament_submission_history' OR $1>=11) AND NOT EXISTS (
                SELECT FROM pg_catalog.pg_constraint c
                WHERE c.conrelid=to_regclass(format('%I.%I','{Schema}',e.table_name)) AND c.contype::text=e.kind
                    AND c.convalidated AND NOT c.condeferrable AND e.columns=ARRAY(
                        SELECT a.attname::text FROM unnest(c.conkey) WITH ORDINALITY k(number,position)
                        JOIN pg_catalog.pg_attribute a ON a.attrelid=c.conrelid AND a.attnum=k.number ORDER BY k.position)
                    AND (e.ref_table IS NULL OR c.confrelid=to_regclass(format('%I.%I','{Schema}',e.ref_table))
                        AND c.confdeltype='a' AND c.confupdtype='a' AND e.ref_columns=ARRAY(
                            SELECT a.attname::text FROM unnest(c.confkey) WITH ORDINALITY k(number,position)
                            JOIN pg_catalog.pg_attribute a ON a.attrelid=c.confrelid AND a.attnum=k.number ORDER BY k.position))
            )) AND NOT EXISTS (SELECT FROM expected_checks e WHERE (e.table_name<>'tournament_home_banner' OR $1>=9) AND NOT EXISTS (
                SELECT FROM pg_catalog.pg_constraint c WHERE c.conrelid=to_regclass(format('%I.%I','{Schema}',e.table_name))
                    AND c.contype='c' AND c.convalidated AND pg_catalog.pg_get_expr(c.conbin,c.conrelid)=e.expression
            )) AND NOT EXISTS (SELECT FROM expected_indexes e WHERE e.since<=$1 AND NOT EXISTS (
                SELECT FROM pg_catalog.pg_index i WHERE i.indexrelid=to_regclass(format('%I.%I','{Schema}',e.name))
                    AND i.indrelid=to_regclass('{Schema}.tournament_execution_refs') AND i.indisvalid AND i.indisready AND i.indislive
                    AND i.indnkeyatts=3 AND i.indnatts=3 AND pg_catalog.pg_get_indexdef(i.indexrelid,1,true)='retry_after'
                    AND pg_catalog.pg_get_indexdef(i.indexrelid,2,true)='reserved_at' AND pg_catalog.pg_get_indexdef(i.indexrelid,3,true)='execution_id'
                    AND pg_catalog.pg_get_expr(i.indpred,i.indrelid)=e.predicate
            ))
            """, connection, transaction);
        command.Parameters.AddWithValue(version);
        if (!Equals(await command.ExecuteScalarAsync(cancellationToken), true))
            throw InvalidHistory("DB의 대회 운영 스키마가 현재 빌드와 일치하지 않습니다.");
    }

    private static async Task RecordBaseline(NpgsqlConnection connection, NpgsqlTransaction transaction, Migration baseline, bool legacy)
    {
        await using var batch = new NpgsqlBatch(connection, transaction);
        batch.BatchCommands.Add(new NpgsqlBatchCommand($"""
            ALTER TABLE {Schema}.schema_version
                ADD COLUMN checksum text,
                ADD COLUMN applied_at timestamptz
            """));
        var update = new NpgsqlBatchCommand($"""
            UPDATE {Schema}.schema_version SET checksum = $1,
                applied_at = CASE WHEN $2 THEN NULL ELSE CURRENT_TIMESTAMP END WHERE version = 1
            """);
        update.Parameters.AddWithValue(baseline.Checksum);
        update.Parameters.AddWithValue(legacy);
        batch.BatchCommands.Add(update);
        batch.BatchCommands.Add(new NpgsqlBatchCommand($"""
            ALTER TABLE {Schema}.schema_version ALTER COLUMN checksum SET NOT NULL,
                ADD CHECK (length(checksum) = 64 AND checksum !~ '[^0-9a-f]')
            """));
        await batch.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteMigration(NpgsqlConnection connection, NpgsqlTransaction transaction, Migration migration)
    {
        try
        {
            await using var command = new NpgsqlCommand(migration.Sql, connection, transaction);
            await command.ExecuteNonQueryAsync();
        }
        catch (PostgresException error)
        {
            throw new ServiceFault(503, $"스키마 v{migration.Version} 적용에 실패했습니다 (SQLSTATE {error.SqlState}).", "operations_database_migration_failed");
        }
    }

    private static Migration[] LoadCatalog()
    {
        var assembly = typeof(PostgreSqlMigrations).Assembly;
        var catalog = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal) && name.EndsWith(".sql", StringComparison.Ordinal))
            .Select(name =>
            {
                var version = int.Parse(name.AsSpan(ResourcePrefix.Length, name.Length - ResourcePrefix.Length - 4),
                    NumberStyles.None, CultureInfo.InvariantCulture);
                using var script = assembly.GetManifestResourceStream(name)
                    ?? throw new InvalidOperationException("Operations database schema resource is missing.");
                using var reader = new StreamReader(script);
                // Git checkouts can use either CRLF or LF.
                var sql = reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
                return new Migration(version, sql, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql))));
            })
            .OrderBy(migration => migration.Version)
            .ToArray();
        if (catalog.Length == 0 || !catalog.Select(migration => migration.Version).SequenceEqual(Enumerable.Range(1, catalog.Length)))
            throw new InvalidOperationException("Operations schema resources must have contiguous unique versions starting at 1.");
        return catalog;
    }

    private static ServiceFault InvalidHistory(string message) => new(503, message, "operations_database_schema");
}
