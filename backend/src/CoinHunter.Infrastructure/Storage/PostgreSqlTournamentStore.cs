using Npgsql;
using NpgsqlTypes;

namespace CoinHunter.Infrastructure.Storage;

// Reuse Operations' connection pool, transaction lock and uncertain commit
// semantics. A tournament is its own bounded aggregate; no game log is copied.
public sealed class PostgreSqlTournamentStore(PostgreSqlAccountStore database) : ITournamentStore
{
    private const string Schema = PostgreSqlMigrations.Schema;
    private static NpgsqlCommand Cmd(NpgsqlConnection connection, NpgsqlTransaction tx, string sql, params object[] values)
    {
        var cmd = new NpgsqlCommand(sql, connection, tx);
        foreach (var value in values) cmd.Parameters.AddWithValue(value);
        return cmd;
    }
    private static async Task<TournamentState?> Load(NpgsqlConnection connection, NpgsqlTransaction tx, Guid id, CancellationToken token)
    {
        await using var cmd = Cmd(connection, tx, $"SELECT payload::text FROM {Schema}.tournaments WHERE id=$1", id);
        return await cmd.ExecuteScalarAsync(token) is string payload ? TournamentRecords.Read<TournamentState>(payload) : null;
    }
    public Task CreateAsync(TournamentPlan plan, CancellationToken token = default) => database.WriteTransaction(async (connection, tx) =>
    {
        TournamentRecords.Validate(plan);
        var existing = await Load(connection, tx, plan.Id, token);
        if (existing is not null)
        {
            // jsonb may reorder object fields; compare the typed projection.
            TournamentRecords.Require(System.Text.Json.JsonElement.DeepEquals(
                System.Text.Json.JsonSerializer.SerializeToElement(existing.Plan, CoinHunter.Contracts.Protocol.JsonOptions),
                System.Text.Json.JsonSerializer.SerializeToElement(plan, CoinHunter.Contracts.Protocol.JsonOptions)), "대회 ID가 이미 사용되었습니다.");
            return true;
        }
        await using var cmd = Cmd(connection, tx, $"INSERT INTO {Schema}.tournaments(id,revision,payload) VALUES($1,1,$2::jsonb)",
            plan.Id, TournamentRecords.Json(new TournamentState(plan)));
        await cmd.ExecuteNonQueryAsync(token);
        return true;
    });
    public Task<TournamentState?> GetAsync(Guid tournamentId, CancellationToken token = default) =>
        database.ReadTransaction((connection, tx) => Load(connection, tx, tournamentId, token));

    private static TournamentExecutionIndex ReadIndex(NpgsqlDataReader reader) =>
        new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4));
    public Task<TournamentExecutionIndex?> FindExecutionAsync(Guid executionId, CancellationToken token = default) =>
        database.ReadTransaction<TournamentExecutionIndex?>(async (connection, tx) =>
        {
            await using var cmd = Cmd(connection, tx, $"""
                SELECT tournament_id,fixture_id,execution_id,state,retry_after FROM {Schema}.tournament_execution_refs
                WHERE execution_id=$1
                """, executionId);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            return await reader.ReadAsync(token) ? ReadIndex(reader) : null;
        });
    public Task<TournamentExecutionIndex[]> PendingAsync(int limit = 32, CancellationToken token = default) =>
        database.ReadTransaction(async (connection, tx) =>
        {
            await using var cmd = Cmd(connection, tx, $"""
                SELECT tournament_id,fixture_id,execution_id,state,retry_after FROM {Schema}.tournament_execution_refs
                WHERE state IN ('reserved','prepared','running','awaiting-records','cancelling')
                AND (retry_after IS NULL OR retry_after<=now())
                ORDER BY retry_after NULLS FIRST,reserved_at,execution_id LIMIT $1
                """, Math.Clamp(limit, 1, 200));
            await using var reader = await cmd.ExecuteReaderAsync(token);
            var result = new List<TournamentExecutionIndex>();
            while (await reader.ReadAsync(token)) result.Add(ReadIndex(reader));
            return result.ToArray();
        });

    public Task<bool> HasExecutionsAsync(CancellationToken token = default) =>
        database.ReadTransaction(async (connection, tx) =>
        {
            await using var cmd = Cmd(connection, tx, $"SELECT EXISTS(SELECT FROM {Schema}.tournament_execution_refs)");
            return await cmd.ExecuteScalarAsync(token) is true;
        });

    public Task<T> ChangeAsync<T>(Guid tournamentId, Func<TournamentState, T> change, CancellationToken token = default) =>
        database.WriteTransaction(async (connection, tx) =>
        {
            var state = await Load(connection, tx, tournamentId, token) ?? throw new ServiceFault(404, "대회를 찾을 수 없습니다.");
            var original = TournamentRecords.Json(state);
            var oldAttempts = state.Attempts.ToDictionary(a => a.ExecutionId);
            var oldNotices = state.Notices.Select(n => n.Id).ToHashSet();
            var result = change(state);
            if (TournamentRecords.Json(state) == original) return result;
            TournamentRecords.Unique(state.Attempts.Select(a => a.ExecutionId));
            foreach (var attempt in state.Attempts)
            {
                if (oldAttempts.TryGetValue(attempt.ExecutionId, out var old))
                {
                    if (old.State == attempt.State && old.RetryAfter == attempt.RetryAfter) continue;
                    await using var update = Cmd(connection, tx, $"""
                        UPDATE {Schema}.tournament_execution_refs SET state=$2,retry_after=$3 WHERE execution_id=$1
                        """, attempt.ExecutionId, attempt.State);
                    update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)attempt.RetryAfter?.UtcDateTime ?? DBNull.Value });
                    await update.ExecuteNonQueryAsync(token);
                }
                else
                {
                    await using var insert = Cmd(connection, tx, $"""
                        INSERT INTO {Schema}.tournament_execution_refs(execution_id,tournament_id,fixture_id,attempt_number,purpose,state,reserved_at,retry_after)
                        VALUES($1,$2,$3,$4,$5,$6,$7,$8)
                        """, attempt.ExecutionId, tournamentId, attempt.FixtureId, attempt.Number, attempt.Purpose, attempt.State, attempt.ReservedAt.UtcDateTime);
                    insert.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)attempt.RetryAfter?.UtcDateTime ?? DBNull.Value });
                    await insert.ExecuteNonQueryAsync(token);
                }
            }
            foreach (var notice in state.Notices.Where(n => !oldNotices.Contains(n.Id)))
            {
                await using var insert = Cmd(connection, tx, $"""
                    INSERT INTO {Schema}.tournament_notice_receipts(notification_id,execution_id,result_version,disposition)
                    VALUES($1,$2,$3,$4)
                    """, notice.Id, notice.ExecutionId, notice.ResultVersion, notice.Disposition);
                await insert.ExecuteNonQueryAsync(token);
            }
            state.Revision++;
            await using var save = Cmd(connection, tx, $"UPDATE {Schema}.tournaments SET revision=$2,payload=$3::jsonb WHERE id=$1",
                tournamentId, state.Revision, TournamentRecords.Json(state));
            await save.ExecuteNonQueryAsync(token);
            return result;
        });
}
