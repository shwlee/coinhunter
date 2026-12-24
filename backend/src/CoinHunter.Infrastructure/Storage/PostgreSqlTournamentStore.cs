using System.Globalization;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace CoinHunter.Infrastructure.Storage;

// Reuse Operations' connection pool, transaction lock and uncertain commit
// semantics. A tournament is its own bounded aggregate; no game log is copied.
public sealed class PostgreSqlTournamentStore(PostgreSqlAccountStore database, ILogger? logger = null) : ITournamentStore
{
    private const string Schema = PostgreSqlMigrations.Schema;
    private readonly TournamentReadFailures failures = new(logger);
    private static NpgsqlCommand Cmd(NpgsqlConnection connection, NpgsqlTransaction tx, string sql, params object[] values)
    {
        var cmd = new NpgsqlCommand(sql, connection, tx);
        foreach (var value in values) cmd.Parameters.AddWithValue(value);
        return cmd;
    }
    private async Task<TournamentState?> Load(NpgsqlConnection connection, NpgsqlTransaction tx, Guid id, CancellationToken token)
    {
        await using var cmd = Cmd(connection, tx, $"SELECT payload::text FROM {Schema}.tournaments WHERE id=$1", id);
        if (await cmd.ExecuteScalarAsync(token) is not string payload) return null;
        try
        {
            var state = TournamentRecords.ReadState(id, payload);
            failures.Recovered(id);
            return state;
        }
        catch (Exception error) when (TournamentReadFailures.IsRecordFailure(error))
        {
            failures.Report(id, error);
            throw;
        }
    }
    public Task CreateAsync(TournamentPlan plan, CancellationToken token = default, TournamentEventSettings? eventSettings = null) => database.WriteTransaction(async (connection, tx) =>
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
        if (eventSettings is not null) TournamentEventTransitions.ValidateSettings(plan, eventSettings);
        await using var cmd = Cmd(connection, tx, $"INSERT INTO {Schema}.tournaments(id,revision,payload) VALUES($1,1,$2::jsonb)",
            plan.Id, TournamentRecords.Json(new TournamentState(plan) { Event = eventSettings }));
        await cmd.ExecuteNonQueryAsync(token);
        return true;
    });
    public Task<TournamentState?> GetAsync(Guid tournamentId, CancellationToken token = default) =>
        database.ReadTransaction((connection, tx) => Load(connection, tx, tournamentId, token));

    public Task<TournamentState[]> ListAsync(CancellationToken token = default) => database.ReadTransaction(async (connection, tx) =>
    {
        await using var cmd = Cmd(connection, tx, $"SELECT id,payload::text FROM {Schema}.tournaments WHERE jsonb_typeof(payload->'event')='object'");
        await using var reader = await cmd.ExecuteReaderAsync(token);
        var result = new List<TournamentState>();
        while (await reader.ReadAsync(token))
        {
            var id = reader.GetGuid(0);
            try
            {
                result.Add(TournamentRecords.ReadState(id, reader.GetString(1)));
                failures.Recovered(id);
            }
            catch (Exception error) when (TournamentReadFailures.IsRecordFailure(error)) { failures.Report(id, error); }
        }
        return result.ToArray();
    });

    public Task<Guid[]> DueRegistrationsAsync(DateTimeOffset now, CancellationToken token = default) => database.ReadTransaction(async (connection, tx) =>
    {
        await using var cmd = Cmd(connection, tx, $"""
            SELECT id,payload->'plan'->>'submissionDeadline' FROM {Schema}.tournaments WHERE jsonb_typeof(payload->'event')='object'
                AND payload->'event'->>'closedAt' IS NULL
                AND (payload->'event'->>'published'='true' OR
                    CASE WHEN jsonb_typeof(payload->'plan'->'submissions')='array'
                        THEN jsonb_array_length(payload->'plan'->'submissions')>0 ELSE false END)
            """);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        var result = new List<Guid>();
        while (await reader.ReadAsync(token))
        {
            var id = reader.GetGuid(0);
            if (reader.IsDBNull(1) || !DateTimeOffset.TryParse(reader.GetString(1), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var deadline))
            {
                failures.Report(id, new InvalidDataException("Invalid submission deadline."));
                continue;
            }
            if (deadline <= now) result.Add(id);
        }
        return result.ToArray();
    });

    public Task<Guid[]> QualificationCandidatesAsync(DateTimeOffset now, CancellationToken token = default) => database.ReadTransaction(async (connection, tx) =>
    {
        await using var cmd = Cmd(connection, tx, $"""
            SELECT id,payload->'plan'->>'startsAt' FROM {Schema}.tournaments
            WHERE jsonb_typeof(payload->'event')='object' AND payload->'event'->>'closedAt' IS NOT NULL
                AND payload->'plan'->'submissions'->64 IS NOT NULL
                AND payload->>'bracket' IS NULL AND payload->>'qualification' IS NULL
            """);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        var result = new List<Guid>();
        while (await reader.ReadAsync(token))
        {
            var id = reader.GetGuid(0);
            if (reader.IsDBNull(1) || !DateTimeOffset.TryParse(reader.GetString(1), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var startsAt))
            {
                failures.Report(id, new InvalidDataException("Invalid tournament start time."));
                continue;
            }
            if (startsAt <= now) result.Add(id);
        }
        return result.ToArray();
    });

    public Task<Guid[]> MainRoundCandidatesAsync(DateTimeOffset now, CancellationToken token = default) => database.ReadTransaction(async (connection, tx) =>
    {
        await using var cmd = Cmd(connection, tx, $"""
            SELECT id,payload->'plan'->>'startsAt' FROM {Schema}.tournaments
            WHERE jsonb_typeof(payload->'event')='object' AND payload->'event'->>'closedAt' IS NOT NULL
                AND jsonb_typeof(payload->'bracket')='object' AND payload->>'mainCompletedAt' IS NULL
                AND payload->>'qualificationReviewRequired' IS DISTINCT FROM 'true'
                AND payload->'mainResultConflicts'->0 IS NULL
            """);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        var result = new List<Guid>();
        while (await reader.ReadAsync(token))
        {
            var id = reader.GetGuid(0);
            if (reader.IsDBNull(1) || !DateTimeOffset.TryParse(reader.GetString(1), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var startsAt))
            {
                failures.Report(id, new InvalidDataException("Invalid tournament start time."));
                continue;
            }
            if (startsAt <= now) result.Add(id);
        }
        return result.ToArray();
    });

    public Task<TournamentBanner?> GetBannerAsync(CancellationToken token = default) => database.ReadTransaction(async (connection, tx) =>
    {
        await using var cmd = Cmd(connection, tx, $"SELECT payload::text FROM {Schema}.tournament_home_banner WHERE singleton");
        return await cmd.ExecuteScalarAsync(token) is string value ? TournamentRecords.Read<TournamentBanner>(value) : null;
    });

    public Task SetBannerAsync(TournamentBanner? banner, CancellationToken token = default) => database.WriteTransaction(async (connection, tx) =>
    {
        if (banner is not null) TournamentRecords.Require((await Load(connection, tx, banner.TournamentId, token))?.Event?.Published == true,
            "게시된 대회에 배너를 연결하세요.");
        if (banner is null)
        {
            await using var remove = Cmd(connection, tx, $"DELETE FROM {Schema}.tournament_home_banner WHERE singleton");
            await remove.ExecuteNonQueryAsync(token);
        }
        else
        {
            await using var update = Cmd(connection, tx, $"""
                INSERT INTO {Schema}.tournament_home_banner(singleton,tournament_id,payload) VALUES(true,$1,$2::jsonb)
                ON CONFLICT(singleton) DO UPDATE SET tournament_id=excluded.tournament_id,payload=excluded.payload
                """, banner.TournamentId, TournamentRecords.Json(banner));
            await update.ExecuteNonQueryAsync(token);
        }
        return true;
    });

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
    public Task<TournamentExecutionIndex[]> PendingAsync(int limit = 32, CancellationToken token = default, Guid[]? excludedTournaments = null) =>
        database.ReadTransaction(async (connection, tx) =>
        {
            await using var cmd = Cmd(connection, tx, $"""
                SELECT tournament_id,fixture_id,execution_id,state,retry_after FROM {Schema}.tournament_execution_refs
                WHERE (state IN ('reserved','prepared','running','awaiting-records','cancelling') OR finalization_pending)
                AND (retry_after IS NULL OR retry_after<=now())
                AND NOT (tournament_id = ANY($2))
                ORDER BY CASE WHEN state='reserved' AND purpose='test' THEN 1 ELSE 0 END,
                    retry_after NULLS FIRST,reserved_at,execution_id LIMIT $1
                """, Math.Clamp(limit, 1, 200), excludedTournaments ?? Array.Empty<Guid>());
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

    public Task<TournamentSubmission?> FindSubmissionVersionAsync(Guid tournamentId, Guid userId, string algorithmId, int revision,
        string language, string sourceHash, CancellationToken token = default) => database.ReadTransaction(async (connection, tx) =>
        {
            await using var lookup = Cmd(connection, tx, $"""
                SELECT payload::text FROM {Schema}.tournament_submission_history
                WHERE tournament_id=$1 AND user_id=$2 AND payload->'submission'->>'algorithmId'=$3
                    AND payload->'submission'->>'revision'=$4 AND payload->'submission'->>'language'=$5
                    AND payload->'submission'->'source'->>'sha256'=$6
                ORDER BY (payload->'submission'->>'submissionOrder')::bigint DESC LIMIT 1
                """, tournamentId, userId, algorithmId, revision.ToString(CultureInfo.InvariantCulture), language, sourceHash);
            return await lookup.ExecuteScalarAsync(token) is string value
                ? TournamentRecords.Read<TournamentSubmissionReceipt>(value).Submission : null;
        });

    private static async Task RememberSubmission(NpgsqlConnection connection, NpgsqlTransaction tx, Guid tournamentId,
        TournamentSubmissionReceipt receipt, CancellationToken token)
    {
        await using var command = Cmd(connection, tx, $"""
            INSERT INTO {Schema}.tournament_submission_history(tournament_id,user_id,request_id,submission_id,payload)
            VALUES($1,$2,$3,$4,$5::jsonb)
            ON CONFLICT(tournament_id,user_id,submission_id) DO NOTHING
            """, tournamentId, receipt.UserId, receipt.RequestId, receipt.Submission.Id, TournamentRecords.Json(receipt));
        await command.ExecuteNonQueryAsync(token);
    }

    public Task<(TournamentState State, TournamentSubmissionReceipt? Receipt)> ChangeSubmissionAsync(Guid tournamentId, Guid userId,
        Guid requestId, Func<TournamentState, TournamentSubmissionReceipt?, TournamentSubmissionReceipt?> change, CancellationToken token = default) =>
        database.WriteTransaction(async (connection, tx) =>
        {
            var state = await Load(connection, tx, tournamentId, token) ?? throw new ServiceFault(404, "대회를 찾을 수 없습니다.");
            var previous = state.SubmissionReceipts.SingleOrDefault(r => r.UserId == userId && r.RequestId == requestId);
            if (previous is null)
            {
                await using var lookup = Cmd(connection, tx, $"""
                    SELECT h.payload::text FROM {Schema}.tournament_submission_history h
                    WHERE h.tournament_id=$1 AND h.user_id=$2 AND (h.request_id=$3 OR h.submission_id =
                        (SELECT submission_id FROM {Schema}.tournament_submission_aliases
                         WHERE tournament_id=$1 AND user_id=$2 AND request_id=$3))
                    """, tournamentId, userId, requestId);
                if (await lookup.ExecuteScalarAsync(token) is string value)
                    previous = TournamentRecords.Read<TournamentSubmissionReceipt>(value) with { RequestId = requestId };
            }
            int count = state.SubmissionReceipts.Count;
            var receipt = change(state, previous);
            if (state.SubmissionReceipts.Count != count)
            {
                foreach (var canonical in state.SubmissionReceipts.Where(r => r.UserId == userId))
                    await RememberSubmission(connection, tx, tournamentId, canonical, token);
                state.SubmissionReceipts.RemoveAll(r => !TournamentRecords.CurrentSubmission(state, r));
                state.Revision++;
                await using var save = Cmd(connection, tx, $"UPDATE {Schema}.tournaments SET revision=$2,payload=$3::jsonb WHERE id=$1",
                    tournamentId, state.Revision, TournamentRecords.Json(state));
                await save.ExecuteNonQueryAsync(token);
            }
            else if (receipt is not null && previous is null)
            {
                var canonical = state.SubmissionReceipts.Single(r => r.UserId == userId && r.Submission.Id == receipt.Submission.Id);
                await RememberSubmission(connection, tx, tournamentId, canonical, token);
                await using var insert = Cmd(connection, tx, $"""
                    INSERT INTO {Schema}.tournament_submission_aliases(tournament_id,user_id,request_id,submission_id)
                    VALUES($1,$2,$3,$4)
                    """, tournamentId, userId, requestId, receipt.Submission.Id);
                await insert.ExecuteNonQueryAsync(token);
            }
            return (state, receipt);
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
                    if (old.State == attempt.State && old.RetryAfter == attempt.RetryAfter &&
                        TournamentRecords.PendingFinalization(old) == TournamentRecords.PendingFinalization(attempt)) continue;
                    await using var update = Cmd(connection, tx, $"""
                        UPDATE {Schema}.tournament_execution_refs SET state=$2,finalization_pending=$3,retry_after=$4 WHERE execution_id=$1
                        """, attempt.ExecutionId, attempt.State, TournamentRecords.PendingFinalization(attempt));
                    update.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.TimestampTz, Value = (object?)attempt.RetryAfter?.UtcDateTime ?? DBNull.Value });
                    await update.ExecuteNonQueryAsync(token);
                }
                else
                {
                    await using var insert = Cmd(connection, tx, $"""
                        INSERT INTO {Schema}.tournament_execution_refs(execution_id,tournament_id,fixture_id,attempt_number,purpose,state,reserved_at,finalization_pending,retry_after)
                        VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9)
                        """, attempt.ExecutionId, tournamentId, attempt.FixtureId, attempt.Number, attempt.Purpose, attempt.State, attempt.ReservedAt.UtcDateTime,
                        TournamentRecords.PendingFinalization(attempt));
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
