using CoinHunter.Infrastructure.Storage;
using Npgsql;

internal static class PostgreSqlMigrationChecks
{
    public static async Task Run(string root, string scenario)
    {
        var connectionString = Environment.GetEnvironmentVariable("COINHUNTER_TEST_POSTGRESQL");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Set COINHUNTER_TEST_POSTGRESQL to an empty disposable database.");
        var status = await PostgreSqlAccountStore.GetSchemaStatus(connectionString);
        Require(status.CurrentVersion == 0 && status.TargetVersion >= 5, "An empty migration test database is required.");
        var target = status.TargetVersion;
        await using var database = NpgsqlDataSource.Create(connectionString);

        if (scenario == "fresh")
        {
            var results = await Task.WhenAll(
                PostgreSqlAccountStore.Migrate(connectionString), PostgreSqlAccountStore.Migrate(connectionString));
            Require(results.All(result => result.IsCurrent), "Concurrent initialization did not reach the current version.");
            var applied = await Scalar<string>(database, "SELECT json_agg(row_to_json(v) ORDER BY version)::text FROM coinhunter_operations.schema_version AS v");
            Require(applied.Length > 0, "Fresh migration history is empty.");
            Require(await Scalar<int>(database, "SELECT count(*)::int FROM coinhunter_operations.schema_version WHERE applied_at IS NOT NULL") == target,
                "Fresh migrations were not all recorded.");
            Require((await PostgreSqlAccountStore.Migrate(connectionString)).IsCurrent, "Migration rerun failed.");
            Require(await Scalar<string>(database, "SELECT json_agg(row_to_json(v) ORDER BY version)::text FROM coinhunter_operations.schema_version AS v") == applied,
                "Migration rerun changed applied history.");
            Console.WriteLine($"PASS PostgreSQL schema v0 → v{target}, concurrent initialization and idempotent rerun.");
            await OperationsImportChecks.Run(root, connectionString);
            return;
        }

        await Execute(database, await File.ReadAllTextAsync(Path.Combine(root, "src/CoinHunter.Infrastructure/Storage/PostgreSql/001.sql")));
        await Execute(database, """
            INSERT INTO coinhunter_operations.users (id, payload) VALUES
                ('fixture-user', '{"id":"fixture-user","email":"postgres-migration@company.test","role":"admin","active":true}');
            INSERT INTO coinhunter_operations.identities (id, payload) VALUES
                ('google:fixture-subject', '{"provider":"google","subject":"fixture-subject","userId":"fixture-user"}');
            INSERT INTO coinhunter_operations.algorithms (id, payload) VALUES
                ('fixture-algorithm', '{"ownerId":"fixture-user","sourceKey":"88888888-8888-4888-8888-888888888888","revision":4}');
            INSERT INTO coinhunter_operations.matches (id, payload) VALUES
                ('fixture-match', '{"request":{"map":{"settings":{"z":0,"a":1}}},"completed":true,"acknowledged":true}');
            INSERT INTO coinhunter_operations.history (id, payload) VALUES
                ('fixture-match', '{"ownerId":"fixture-user","matchId":"fixture-match","playedAt":"2026-01-01T00:00:00.0000000+00:00"}');
            """);
        const string records = """
            SELECT json_build_object(
                'users', (SELECT payload FROM coinhunter_operations.users WHERE id = 'fixture-user'),
                'identities', (SELECT payload FROM coinhunter_operations.identities WHERE id = 'google:fixture-subject'),
                'algorithms', (SELECT payload FROM coinhunter_operations.algorithms WHERE id = 'fixture-algorithm'),
                'match_text', (SELECT payload::text FROM coinhunter_operations.matches WHERE id = 'fixture-match'),
                'history', (SELECT payload FROM coinhunter_operations.history WHERE id = 'fixture-match')
            )::text
            """;
        var before = await Scalar<string>(database, records);
        Require((await PostgreSqlAccountStore.GetSchemaStatus(connectionString)) is { CurrentVersion: 1, LegacyBaseline: true },
            "The original v1 layout was not recognized.");

        foreach (var drift in new[]
        {
            (Remove: "ALTER TABLE coinhunter_operations.matches DROP CONSTRAINT matches_pkey",
             Restore: "ALTER TABLE coinhunter_operations.matches ADD PRIMARY KEY (id)"),
            (Remove: "ALTER TABLE coinhunter_operations.history DROP CONSTRAINT history_owner_id_fkey",
             Restore: "ALTER TABLE coinhunter_operations.history ADD FOREIGN KEY (owner_id) REFERENCES coinhunter_operations.users (id)"),
            (Remove: "DROP INDEX coinhunter_operations.matches_request",
             Restore: "CREATE UNIQUE INDEX matches_request ON coinhunter_operations.matches ((payload->>'owner'), (payload->>'requestKey'))")
        })
        {
            await Execute(database, drift.Remove);
            await ExpectFault(() => PostgreSqlAccountStore.Migrate(connectionString), "operations_database_schema");
            Require((await PostgreSqlAccountStore.GetSchemaStatus(connectionString)) is { CurrentVersion: 1, LegacyBaseline: true } &&
                await Scalar<string>(database, records) == before, "A missing constraint changed v1 data or registered the baseline.");
            await Execute(database, drift.Restore);
        }

        // The second index collides after the first index and baseline bookkeeping have executed.
        await Execute(database, "CREATE INDEX history_owner_played_at ON coinhunter_operations.users (id)");
        await ExpectFault(() => PostgreSqlAccountStore.Migrate(connectionString), "operations_database_migration_failed");
        Require((await PostgreSqlAccountStore.GetSchemaStatus(connectionString)) is { CurrentVersion: 1, LegacyBaseline: true },
            "Failed migration left a partial schema version.");
        Require(await Scalar<bool>(database, "SELECT to_regclass('coinhunter_operations.algorithms_owner') IS NULL"), "Failed migration leaked an index.");
        Require(await Scalar<string>(database, records) == before, "Failed migration changed operation records.");
        await Execute(database, "DROP INDEX coinhunter_operations.history_owner_played_at");

        Require((await PostgreSqlAccountStore.Migrate(connectionString)).IsCurrent, "Legacy v1 upgrade failed.");
        Require(await Scalar<string>(database, records) == before, "Legacy v1 data or match request encoding changed.");
        Require(await Scalar<bool>(database, "SELECT applied_at IS NULL FROM coinhunter_operations.schema_version WHERE version = 1"),
            "Legacy registration fabricated an application timestamp.");
        Require(await Scalar<bool>(database, "SELECT to_regclass('coinhunter_operations.history_owner_played_at') IS NOT NULL"),
            "Upgrade did not add the history index.");

        if (target >= 8)
        {
            await Execute(database, """
                DROP TABLE IF EXISTS coinhunter_operations.tournament_submission_aliases, coinhunter_operations.tournament_submission_history, coinhunter_operations.tournament_home_banner;
                DROP INDEX coinhunter_operations.tournament_pending_finalization;
                ALTER TABLE coinhunter_operations.tournament_execution_refs DROP COLUMN finalization_pending;
                DELETE FROM coinhunter_operations.schema_version WHERE version >= 8;
                INSERT INTO coinhunter_operations.tournaments(id,revision,payload) VALUES
                    ('10000000-0000-0000-0000-000000000001',1,'{"attempts":[{"executionId":"10000000-0000-0000-0000-000000000002","cleanupConfirmed":true}]}');
                INSERT INTO coinhunter_operations.tournament_execution_refs(execution_id,tournament_id,fixture_id,attempt_number,purpose,state,reserved_at) VALUES
                    ('10000000-0000-0000-0000-000000000002','10000000-0000-0000-0000-000000000001','10000000-0000-0000-0000-000000000003',1,'official','accepted',now());
                """);
            Require((await PostgreSqlAccountStore.GetSchemaStatus(connectionString)) is { CurrentVersion: 7, IsCurrent: false },
                "v7 was not recognized before finalization migration.");
            Require((await PostgreSqlAccountStore.Migrate(connectionString)).IsCurrent &&
                await Scalar<bool>(database, "SELECT finalization_pending FROM coinhunter_operations.tournament_execution_refs"),
                "v8 did not recover the pending finalization of a v7 completed attempt.");
            await Execute(database, "DELETE FROM coinhunter_operations.tournament_execution_refs; DELETE FROM coinhunter_operations.tournaments;");
        }
        if (target >= 10)
        {
            await Execute(database, """
                DROP TABLE coinhunter_operations.tournament_submission_aliases, coinhunter_operations.tournament_submission_history;
                DELETE FROM coinhunter_operations.schema_version WHERE version >= 10;
                INSERT INTO coinhunter_operations.tournaments(id,revision,payload) VALUES
                    ('10000000-0000-0000-0000-000000000010',1,'{"plan":{"submissions":[{"id":"10000000-0000-0000-0000-000000000016"}]},"submissionReceipts":[
                        {"userId":"10000000-0000-0000-0000-000000000011","requestId":"10000000-0000-0000-0000-000000000012","submission":{"id":"10000000-0000-0000-0000-000000000013","submissionOrder":1}},
                        {"userId":"10000000-0000-0000-0000-000000000011","requestId":"10000000-0000-0000-0000-000000000014","submission":{"id":"10000000-0000-0000-0000-000000000013","submissionOrder":1}},
                        {"userId":"10000000-0000-0000-0000-000000000011","requestId":"10000000-0000-0000-0000-000000000015","submission":{"id":"10000000-0000-0000-0000-000000000016","submissionOrder":2}}
                    ]}');
                """);
            Require((await PostgreSqlAccountStore.GetSchemaStatus(connectionString)).CurrentVersion == 9 &&
                (await PostgreSqlAccountStore.Migrate(connectionString)).IsCurrent &&
                await Scalar<int>(database, "SELECT jsonb_array_length(payload->'submissionReceipts') FROM coinhunter_operations.tournaments") == 1 &&
                await Scalar<int>(database, "SELECT count(*)::int FROM coinhunter_operations.tournament_submission_history") == 2 &&
                await Scalar<long>(database, "SELECT (payload->>'lastSubmissionOrder')::bigint FROM coinhunter_operations.tournaments") == 2 &&
                await Scalar<Guid>(database, "SELECT submission_id FROM coinhunter_operations.tournament_submission_aliases WHERE request_id='10000000-0000-0000-0000-000000000014'") ==
                    Guid.Parse("10000000-0000-0000-0000-000000000013"), "v11 did not preserve current and historical submissions and legacy retry IDs.");
            await Execute(database, "DELETE FROM coinhunter_operations.tournament_submission_aliases; DELETE FROM coinhunter_operations.tournament_submission_history; DELETE FROM coinhunter_operations.tournaments;");
        }
        if (target >= 7)
        {
            foreach (var drift in new[]
            {
                (Remove: "ALTER TABLE coinhunter_operations.tournament_execution_refs DROP COLUMN purpose",
                 Restore: "ALTER TABLE coinhunter_operations.tournament_execution_refs ADD COLUMN purpose text NOT NULL CHECK (purpose IN ('official','test'))"),
                (Remove: "ALTER TABLE coinhunter_operations.tournament_execution_refs DROP CONSTRAINT tournament_execution_refs_tournament_id_fkey",
                 Restore: "ALTER TABLE coinhunter_operations.tournament_execution_refs ADD FOREIGN KEY (tournament_id) REFERENCES coinhunter_operations.tournaments(id)"),
                (Remove: "ALTER TABLE coinhunter_operations.tournament_notice_receipts DROP CONSTRAINT tournament_notice_receipts_execution_id_result_version_key",
                 Restore: "ALTER TABLE coinhunter_operations.tournament_notice_receipts ADD UNIQUE (execution_id,result_version)"),
                (Remove: "DROP INDEX coinhunter_operations.tournament_pending_executions; CREATE INDEX tournament_pending_executions ON coinhunter_operations.tournament_execution_refs(execution_id)",
                 Restore: "DROP INDEX coinhunter_operations.tournament_pending_executions; CREATE INDEX tournament_pending_executions ON coinhunter_operations.tournament_execution_refs(retry_after,reserved_at,execution_id) WHERE state IN ('reserved','prepared','running','awaiting-records','cancelling')")
            })
            {
                await Execute(database, drift.Remove);
                await ExpectFault(() => PostgreSqlAccountStore.GetSchemaStatus(connectionString), "operations_database_schema");
                await ExpectFault(() => PostgreSqlAccountStore.Migrate(connectionString), "operations_database_schema");
                await Execute(database, drift.Restore);
            }
            await Execute(database, "ALTER INDEX coinhunter_operations.tournament_pending_executions RENAME TO tournament_pending_test");
            await ExpectFault(() => PostgreSqlAccountStore.GetSchemaStatus(connectionString), "operations_database_schema");
            await Execute(database, """
                DROP TABLE IF EXISTS coinhunter_operations.tournament_submission_aliases, coinhunter_operations.tournament_submission_history, coinhunter_operations.tournament_home_banner, coinhunter_operations.tournament_notice_receipts, coinhunter_operations.tournament_execution_refs, coinhunter_operations.tournaments;
                DELETE FROM coinhunter_operations.schema_version WHERE version >= 7;
                """);
            Require((await PostgreSqlAccountStore.GetSchemaStatus(connectionString)) is { CurrentVersion: 6, IsCurrent: false },
                "A pre-tournament schema was not reported as pending.");
            Require((await PostgreSqlAccountStore.Migrate(connectionString)).IsCurrent && await Scalar<string>(database, records) == before,
                "Upgrading v6 to the tournament schema changed existing operation records.");
        }
        if (target >= 6)
        {
            await Execute(database, "ALTER INDEX coinhunter_operations.algorithms_active_publication_id RENAME TO algorithms_publication_test");
            await ExpectFault(() => PostgreSqlAccountStore.GetSchemaStatus(connectionString), "operations_database_schema");
            await Execute(database, """
                DROP INDEX coinhunter_operations.algorithms_publication_test;
                DROP TABLE IF EXISTS coinhunter_operations.tournament_submission_aliases, coinhunter_operations.tournament_submission_history, coinhunter_operations.tournament_home_banner, coinhunter_operations.tournament_notice_receipts, coinhunter_operations.tournament_execution_refs, coinhunter_operations.tournaments;
                DELETE FROM coinhunter_operations.schema_version WHERE version >= 6;
                """);
            Require((await PostgreSqlAccountStore.GetSchemaStatus(connectionString)) is { CurrentVersion: 5, IsCurrent: false },
                "A schema without the publication index was not reported as pending.");
            Require((await PostgreSqlAccountStore.Migrate(connectionString)).IsCurrent && await Scalar<string>(database, records) == before,
                "Upgrading v5 to the publication index changed existing operation records.");
            await Execute(database, """
                DROP INDEX coinhunter_operations.algorithms_active_publication_id;
                DROP INDEX coinhunter_operations.algorithms_active_owner_ordinal;
                DROP TABLE IF EXISTS coinhunter_operations.tournament_submission_aliases, coinhunter_operations.tournament_submission_history, coinhunter_operations.tournament_home_banner, coinhunter_operations.tournament_notice_receipts, coinhunter_operations.tournament_execution_refs, coinhunter_operations.tournaments;
                DELETE FROM coinhunter_operations.schema_version WHERE version >= 5;
                """);
            Require((await PostgreSqlAccountStore.GetSchemaStatus(connectionString)) is { CurrentVersion: 4, IsCurrent: false },
                "A pre-deletion schema was not reported as pending.");
            Require((await PostgreSqlAccountStore.Migrate(connectionString)).IsCurrent && await Scalar<string>(database, records) == before,
                "Upgrading v4 to the soft deletion schema changed existing operation records.");
            await Execute(database, """
                DROP TABLE coinhunter_operations.map_display_order, coinhunter_operations.maps, coinhunter_operations.map_revisions;
                DROP INDEX coinhunter_operations.algorithms_active_publication_id;
                DROP INDEX coinhunter_operations.algorithms_active_owner_ordinal;
                DROP TABLE IF EXISTS coinhunter_operations.tournament_submission_aliases, coinhunter_operations.tournament_submission_history, coinhunter_operations.tournament_home_banner, coinhunter_operations.tournament_notice_receipts, coinhunter_operations.tournament_execution_refs, coinhunter_operations.tournaments;
                DELETE FROM coinhunter_operations.schema_version WHERE version >= 4;
                """);
            Require((await PostgreSqlAccountStore.GetSchemaStatus(connectionString)) is { CurrentVersion: 3, IsCurrent: false },
                "A pre-map schema was not reported as pending.");
            Require((await PostgreSqlAccountStore.Migrate(connectionString)).IsCurrent && await Scalar<string>(database, records) == before,
                "Upgrading v3 to the map schema changed existing operation records.");
        }
        await Execute(database, "ALTER INDEX coinhunter_operations.algorithms_active_owner_ordinal RENAME TO algorithms_active_test");
        await ExpectFault(() => PostgreSqlAccountStore.GetSchemaStatus(connectionString), "operations_database_schema");
        await Execute(database, "ALTER INDEX coinhunter_operations.algorithms_active_test RENAME TO algorithms_active_owner_ordinal");
        await Execute(database, "ALTER TABLE coinhunter_operations.maps DROP CONSTRAINT maps_published_revision_fkey");
        await ExpectFault(() => PostgreSqlAccountStore.GetSchemaStatus(connectionString), "operations_database_schema");
        await Execute(database, """
            ALTER TABLE coinhunter_operations.maps ADD CONSTRAINT maps_published_revision_fkey
            FOREIGN KEY (id, published_revision) REFERENCES coinhunter_operations.map_revisions (map_id, revision)
            DEFERRABLE INITIALLY DEFERRED;
            """);

        await Execute(database, "ALTER TABLE coinhunter_operations.matches DROP CONSTRAINT matches_pkey");
        await ExpectFault(() => PostgreSqlAccountStore.GetSchemaStatus(connectionString), "operations_database_schema");
        await Execute(database, "ALTER TABLE coinhunter_operations.matches ADD PRIMARY KEY (id)");
        Require((await PostgreSqlAccountStore.GetSchemaStatus(connectionString)).IsCurrent,
            "Restoring the required primary key did not restore schema status.");

        await Execute(database, "UPDATE coinhunter_operations.schema_version SET checksum = repeat('0', 64) WHERE version = 1");
        await ExpectFault(() => PostgreSqlAccountStore.GetSchemaStatus(connectionString), "operations_database_schema");
        await ExpectFault(() => PostgreSqlAccountStore.Migrate(connectionString), "operations_database_schema");
        Require(await Scalar<int>(database, "SELECT max(version) FROM coinhunter_operations.schema_version") == target,
            "Checksum rejection changed the recorded versions.");
        Console.WriteLine($"PASS PostgreSQL legacy v1 → v{target}, data preservation, transactional rollback, retry and checksum drift rejection.");
    }

    private static async Task Execute(NpgsqlDataSource database, string sql)
    {
        await using var command = database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T> Scalar<T>(NpgsqlDataSource database, string sql)
    {
        await using var command = database.CreateCommand(sql);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    private static async Task ExpectFault(Func<Task> run, string code)
    {
        try { await run(); }
        catch (ServiceFault fault) when (fault.Code == code) { return; }
        throw new InvalidOperationException("Expected service fault " + code);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
