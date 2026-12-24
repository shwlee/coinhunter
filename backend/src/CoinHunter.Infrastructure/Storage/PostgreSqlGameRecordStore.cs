using System.Data;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CoinHunter.Contracts;
using Npgsql;

namespace CoinHunter.Infrastructure.Storage;

public sealed class PostgreSqlGameRecordStore : IGameRecordStore
{
    private const string Schema = GamePostgreSqlMigrations.Schema;
    private readonly NpgsqlDataSource database;
    public PostgreSqlGameRecordStore(string connectionString) => database = GamePostgreSqlMigrations.Open(connectionString);

    public async Task VerifyAsync(CancellationToken token = default)
    {
        var status = await GamePostgreSqlMigrations.Status(database, token);
        if (!status.IsCurrent)
            throw new ServiceFault(503, $"게임 DB 스키마가 v{status.CurrentVersion}입니다. maintenance migrate-games로 v{status.TargetVersion}까지 적용하세요.", "game_database_schema");
    }

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, Protocol.JsonOptions);

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction transaction, string sql, params object[] values)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var value in values) command.Parameters.AddWithValue(value);
        return command;
    }

    private async Task<T> Transaction<T>(bool write, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> action, CancellationToken token)
    {
        try
        {
            await using var connection = await database.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(write ? IsolationLevel.ReadCommitted : IsolationLevel.RepeatableRead, token);
            var result = await action(connection, transaction);
            if (write) await transaction.CommitAsync(token);
            return result;
        }
        catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw GameRecordValidation.Invalid("Game storage identity conflict.");
        }
        catch (NpgsqlException) { throw GamePostgreSqlMigrations.Unavailable(); }
        catch (TimeoutException) { throw GamePostgreSqlMigrations.Unavailable(); }
    }

    private static async Task<int> Execute(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token, string sql, params object[] values)
    {
        await using var command = Command(connection, transaction, sql, values);
        return await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<T[]> Read<T>(NpgsqlConnection connection, NpgsqlTransaction transaction,
        CancellationToken token, string sql, params object[] values)
    {
        await using var command = Command(connection, transaction, sql, values);
        await using var reader = await command.ExecuteReaderAsync(token);
        var result = new List<T>();
        while (await reader.ReadAsync(token))
            result.Add(JsonSerializer.Deserialize<T>(reader.GetString(0), Protocol.JsonOptions)!);
        return result.ToArray();
    }

    private static async Task<(GameRegistration Registration, GameProgress Progress, GameIngestionState? Ingestion)?> Registration(
        NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, bool locked, CancellationToken token)
    {
        await using var command = Command(connection, transaction, $"""
            SELECT request::text, created_at, state, started_event_ms, finished_event_ms, started_at, ended_at,
                environment::text, random_seed, ingestion::text
            FROM {Schema}.executions WHERE execution_id=$1
            {(locked ? "FOR UPDATE" : "")}
            """, id);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        var request = JsonSerializer.Deserialize<ExecutionRequest>(reader.GetString(0), Protocol.JsonOptions)!;
        return (new(request, reader.GetFieldValue<DateTimeOffset>(1)),
            new(reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetDouble(3), reader.IsDBNull(4) ? null : reader.GetDouble(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5), reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                reader.IsDBNull(7) ? null : JsonSerializer.Deserialize<GameExecutionEnvironment>(reader.GetString(7), Protocol.JsonOptions),
                reader.IsDBNull(8) ? null : reader.GetString(8)),
            reader.IsDBNull(9) ? null : JsonSerializer.Deserialize<GameIngestionState>(reader.GetString(9), Protocol.JsonOptions));
    }

    private static async Task<long> Checkpoint(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id, CancellationToken token)
    {
        await using var command = Command(connection, transaction, $"SELECT last_seq FROM {Schema}.journal_checkpoints WHERE execution_id=$1", id);
        return (long)(await command.ExecuteScalarAsync(token) ?? throw GameRecordValidation.Invalid("Game checkpoint is missing."));
    }

    private static async Task<GameStoredResult?> Result(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid id, int? version, CancellationToken token)
    {
        await using var command = Command(connection, transaction, $"""
            SELECT r.result::text,r.verification,r.finalized_at,o.notification_id
            FROM {Schema}.execution_results r LEFT JOIN {Schema}.result_outbox o USING(execution_id,result_version)
            WHERE r.execution_id=$1 {(version.HasValue ? "AND r.result_version=$2" : "")}
            ORDER BY r.result_version DESC LIMIT 1
            """, version.HasValue ? [id, version.Value] : [id]);
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        return new(JsonSerializer.Deserialize<FinalExecutionResult>(reader.GetString(0), Protocol.JsonOptions)!,
            reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2), reader.IsDBNull(3) ? null : reader.GetGuid(3));
    }

    public Task RegisterAsync(GameRegistration registration, CancellationToken token = default) =>
        Transaction(true, async (connection, transaction) =>
        {
            GameRecordValidation.Register(registration);
            var request = registration.Request;
            var id = request.MatchId;
            var hash = GameRecordValidation.Fingerprint(request);
            var inserted = await Execute(connection, transaction, token, $"""
                INSERT INTO {Schema}.executions(execution_id,request_id,request_hash,request,created_at,state)
                VALUES($1,$2,$3,$4::jsonb,$5,'accepted') ON CONFLICT(execution_id) DO NOTHING
                """, id, request.RequestId, hash, Json(request), registration.CreatedAt.UtcDateTime);
            if (inserted == 0)
            {
                // PostgreSQL jsonb is free to reorder JSON object fields.
                // Compare the original request fingerprint, not reserialized jsonb.
                await using var existing = Command(connection, transaction,
                    $"SELECT request_hash FROM {Schema}.executions WHERE execution_id=$1 FOR UPDATE", id);
                if (!Equals(await existing.ExecuteScalarAsync(token), hash))
                    throw GameRecordValidation.Invalid("Execution identity conflict.");
                return true;
            }
            foreach (var participant in request.Participants)
                await Execute(connection, transaction, token, $"""
                    INSERT INTO {Schema}.execution_participants(execution_id,player_id,run_id,payload)
                    VALUES($1,$2,$3,$4::jsonb)
                    """, id, participant.PlayerId, participant.RunId, Json(new GameParticipant(participant)));
            await Execute(connection, transaction, token, $"INSERT INTO {Schema}.journal_checkpoints VALUES($1,0)", id);
            return true;
        }, token);

    public Task<GameRecordHeader?> GetAsync(Guid executionId, CancellationToken token = default) => Transaction<GameRecordHeader?>(false,
        async (connection, transaction) =>
        {
            var registration = await Registration(connection, transaction, executionId, false, token);
            if (registration is null) return null;
            var participants = await Read<GameParticipant>(connection, transaction, token,
                $"SELECT payload::text FROM {Schema}.execution_participants WHERE execution_id=$1 ORDER BY player_id", executionId);
            return new(registration.Value.Registration, registration.Value.Progress, participants,
                await Checkpoint(connection, transaction, executionId, token),
                GameRecordValidation.WithIngestion(await Result(connection, transaction, executionId, null, token), registration.Value.Ingestion),
                registration.Value.Ingestion);
        }, token);

    public Task<Guid?> FindExecutionByRequestAsync(Guid requestId, CancellationToken token = default) =>
        Transaction<Guid?>(false, async (connection, transaction) =>
        {
            await using var command = Command(connection, transaction,
                $"SELECT execution_id FROM {Schema}.executions WHERE request_id=$1", requestId);
            return await command.ExecuteScalarAsync(token) is Guid id ? id : null;
        }, token);

    public Task<GameRecordSummary[]> ListAsync(string? state, int offset = 0, int limit = 100, CancellationToken token = default)
    {
        GameRecordValidation.ListPage(state, offset, limit);
        return Transaction(false, (connection, transaction) => Read<GameRecordSummary>(connection, transaction, token, $"""
            SELECT jsonb_build_object('executionId',e.execution_id,'createdAt',e.created_at,'state',e.state,
                'mapId',e.request->'map'->>'id','checkpoint',c.last_seq,'ingestion',e.ingestion,
                'verification',CASE WHEN r.verification='verified' AND e.ingestion->>'status' IS DISTINCT FROM 'complete'
                    THEN 'unverified' ELSE r.verification END)::text
            FROM {Schema}.executions e JOIN {Schema}.journal_checkpoints c USING(execution_id)
            LEFT JOIN LATERAL (SELECT verification FROM {Schema}.execution_results
                WHERE execution_id=e.execution_id ORDER BY result_version DESC LIMIT 1) r ON true
            WHERE ($1='' OR e.state=$1) ORDER BY e.created_at DESC,e.execution_id DESC OFFSET $2 LIMIT $3
            """, state ?? "", offset, limit), token);
    }

    public Task ApplyAsync(Guid executionId, GameRecordBatch batch, CancellationToken token = default) =>
        Transaction(true, async (connection, transaction) =>
        {
            var registration = await Registration(connection, transaction, executionId, true, token)
                ?? throw new ServiceFault(404, "게임 DB에서 실행 기록을 찾을 수 없습니다.");
            GameRecordValidation.Batch(registration.Registration.Request, batch);
            long checkpoint = await Checkpoint(connection, transaction, executionId, token);
            if (GameRecordValidation.AlreadyApplied(checkpoint, batch))
            {
                var existing = await Read<GameJournalEntry>(connection, transaction, token, $"""
                    SELECT jsonb_build_object('sequence',seq,'digest',digest,'eventType',event_type)::text
                    FROM {Schema}.journal_entries WHERE execution_id=$1 AND seq BETWEEN $2 AND $3 ORDER BY seq
                    """, executionId, batch.Entries[0].Sequence, batch.Entries[^1].Sequence);
                if (!existing.SequenceEqual(batch.Entries)) throw GameRecordValidation.Invalid("Journal replay conflicts with stored events.");
                return true;
            }
            await using (var command = Command(connection, transaction,
                $"SELECT EXISTS(SELECT FROM {Schema}.execution_results WHERE execution_id=$1 AND verification='verified')", executionId))
                if (Equals(await command.ExecuteScalarAsync(token), true))
                    throw GameRecordValidation.Invalid("Verified result already finalized.");
            await Execute(connection, transaction, token, $"""
                INSERT INTO {Schema}.journal_entries(execution_id,seq,digest,event_type)
                SELECT $1,j.sequence,j.digest,j."eventType" FROM jsonb_to_recordset($2::jsonb) j(sequence bigint,digest text,"eventType" text)
                """, executionId, Json(batch.Entries));
            foreach (var participant in batch.Participants)
                await Execute(connection, transaction, token,
                    $"UPDATE {Schema}.execution_participants SET payload=$3::jsonb WHERE execution_id=$1 AND player_id=$2",
                    executionId, participant.Participant.PlayerId, Json(participant));

            // Read only the affected keys; the execution-row lock serializes
            // competing batches without blocking any unrelated game.
            if (batch.Turns.Length > 0)
            {
                var old = (await Read<GameTurn>(connection, transaction, token, $"""
                    SELECT payload::text FROM {Schema}.game_turns WHERE execution_id=$1 AND (player_id,turn) IN
                    (SELECT j."playerId",j.turn FROM jsonb_to_recordset($2::jsonb) j("playerId" integer,turn integer))
                    """, executionId, Json(batch.Turns))).ToDictionary(t => (t.PlayerId, t.Turn));
                foreach (var turn in batch.Turns)
                    if (old.TryGetValue((turn.PlayerId, turn.Turn), out var previous))
                        GameRecordValidation.TurnUpdate(previous, turn);
                await Execute(connection, transaction, token, $"""
                    INSERT INTO {Schema}.game_turns(execution_id,player_id,turn,last_seq,payload)
                    SELECT $1,(j->>'playerId')::integer,(j->>'turn')::integer,(j->>'lastSequence')::bigint,j
                    FROM jsonb_array_elements($2::jsonb) AS rows(j)
                    ON CONFLICT(execution_id,player_id,turn) DO UPDATE SET last_seq=EXCLUDED.last_seq,payload=EXCLUDED.payload
                    """, executionId, Json(batch.Turns));
            }
            if (batch.Calls.Length > 0)
            {
                var turnKeys = (await Read<GameTurn>(connection, transaction, token, $"""
                    SELECT payload::text FROM {Schema}.game_turns WHERE execution_id=$1 AND (player_id,turn) IN
                    (SELECT j."playerId",j.turn FROM jsonb_to_recordset($2::jsonb) j("playerId" integer,turn integer))
                    """, executionId, Json(batch.Calls))).ToDictionary(t => (t.PlayerId, t.Turn));
                var old = (await Read<GameMoveCall>(connection, transaction, token, $"""
                    SELECT payload::text FROM {Schema}.move_calls WHERE execution_id=$1 AND (run_id,call_id) IN
                    (SELECT j."runId",j."callId" FROM jsonb_to_recordset($2::jsonb) j("runId" uuid,"callId" bigint))
                    """, executionId, Json(batch.Calls))).ToDictionary(c => (c.RunId, c.CallId));
                foreach (var call in batch.Calls)
                {
                    if (!turnKeys.TryGetValue((call.PlayerId, call.Turn), out var turn) || turn.CallId != call.CallId)
                        throw GameRecordValidation.Invalid("Call does not match stored turn.");
                    if (old.TryGetValue((call.RunId, call.CallId), out var previous))
                        GameRecordValidation.CallUpdate(previous, call);
                }
                await Execute(connection, transaction, token, $"""
                    INSERT INTO {Schema}.move_calls(execution_id,player_id,run_id,call_id,turn,last_seq,payload)
                    SELECT $1,(j->>'playerId')::integer,(j->>'runId')::uuid,(j->>'callId')::bigint,
                        (j->>'turn')::integer,(j->>'lastSequence')::bigint,j
                    FROM jsonb_array_elements($2::jsonb) AS rows(j)
                    ON CONFLICT(execution_id,run_id,call_id) DO UPDATE SET last_seq=EXCLUDED.last_seq,payload=EXCLUDED.payload
                    """, executionId, Json(batch.Calls));
            }
            if (batch.Progress is { } progress)
                await Execute(connection, transaction, token, $"""
                    UPDATE {Schema}.executions SET state=$2::jsonb->>'state',
                        started_event_ms=($2::jsonb->>'startedEventMs')::double precision,
                        finished_event_ms=($2::jsonb->>'finishedEventMs')::double precision,
                        started_at=($2::jsonb->>'startedAt')::timestamptz,ended_at=($2::jsonb->>'endedAt')::timestamptz,
                        environment=nullif($2::jsonb->'environment','null'::jsonb),random_seed=$2::jsonb->>'randomSeed'
                    WHERE execution_id=$1
                    """, executionId, Json(progress));
            await Execute(connection, transaction, token,
                $"UPDATE {Schema}.journal_checkpoints SET last_seq=$2 WHERE execution_id=$1", executionId, batch.Entries[^1].Sequence);
            return true;
        }, token);

    public async IAsyncEnumerable<GameJournalEntry> ReadJournalAsync(Guid executionId, [EnumeratorCancellation] CancellationToken token = default)
    {
        long after = 0;
        while (true)
        {
            var batch = await Transaction(false, (connection, transaction) => Read<GameJournalEntry>(connection, transaction, token, $"""
                SELECT jsonb_build_object('sequence',seq,'digest',digest,'eventType',event_type)::text
                FROM {Schema}.journal_entries WHERE execution_id=$1 AND seq>$2 ORDER BY seq LIMIT 1024
                """, executionId, after), token);
            foreach (var entry in batch)
            {
                token.ThrowIfCancellationRequested();
                yield return entry;
                after = entry.Sequence;
            }
            if (batch.Length < 1024) yield break;
        }
    }

    public Task<GameTurn[]> TurnsAsync(Guid executionId, int playerId, int afterTurn = 0, int limit = 100, CancellationToken token = default)
    {
        GameRecordValidation.Page(executionId, playerId, afterTurn, limit);
        return Transaction(false, (connection, transaction) => Read<GameTurn>(connection, transaction, token,
            $"SELECT payload::text FROM {Schema}.game_turns WHERE execution_id=$1 AND player_id=$2 AND turn>$3 ORDER BY turn LIMIT $4",
            executionId, playerId, afterTurn, limit), token);
    }

    public Task<GameMoveCall[]> CallsAsync(Guid executionId, int playerId, long afterCall = 0, int limit = 100, CancellationToken token = default)
    {
        GameRecordValidation.Page(executionId, playerId, afterCall, limit);
        return Transaction(false, (connection, transaction) => Read<GameMoveCall>(connection, transaction, token,
            $"SELECT payload::text FROM {Schema}.move_calls WHERE execution_id=$1 AND player_id=$2 AND call_id>$3 ORDER BY call_id LIMIT $4",
            executionId, playerId, afterCall, limit), token);
    }

    public Task<GameStoredResult?> ResultAsync(Guid executionId, int version, CancellationToken token = default)
    {
        if (version <= 0) throw new ArgumentOutOfRangeException(nameof(version));
        return Transaction(false, async (connection, transaction) =>
        {
            var registration = await Registration(connection, transaction, executionId, false, token);
            return registration is null ? null : GameRecordValidation.WithIngestion(
                await Result(connection, transaction, executionId, version, token), registration.Value.Ingestion);
        }, token);
    }

    public Task<GameStoredResult> StoreResultAsync(FinalExecutionResult result, bool verify, CancellationToken token = default, GameIngestionState? ingestion = null) =>
        Transaction(true, async (connection, transaction) =>
        {
            var id = result.MatchId;
            var registration = await Registration(connection, transaction, id, true, token)
                ?? throw new ServiceFault(404, "게임 DB에서 실행 기록을 찾을 수 없습니다.");
            var totals = new Dictionary<int, (long Invoked, long Measured, long Unknown, long Ns)>();
            var scores = new Dictionary<int, int>();
            if (verify)
            {
                await using var command = Command(connection, transaction, $"""
                    SELECT player_id,count(*) FILTER(WHERE invoked IS TRUE),count(elapsed_ns),
                        count(*) FILTER(WHERE invoked IS NULL),coalesce(sum(elapsed_ns),0)::bigint
                    FROM {Schema}.move_calls WHERE execution_id=$1 GROUP BY player_id
                    """, id);
                await using (var reader = await command.ExecuteReaderAsync(token))
                    while (await reader.ReadAsync(token))
                        totals.Add(reader.GetInt32(0), (reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3), reader.GetInt64(4)));
            }
            if (verify || ingestion?.ScoreVerified == true)
            {
                await using var finalScores = Command(connection, transaction, $"""
                    SELECT DISTINCT ON (player_id) player_id,score_after FROM {Schema}.game_turns
                    WHERE execution_id=$1 AND score_after IS NOT NULL ORDER BY player_id,turn DESC
                    """, id);
                await using var scoreRows = await finalScores.ExecuteReaderAsync(token);
                while (await scoreRows.ReadAsync(token)) scores.Add(scoreRows.GetInt32(0), scoreRows.GetInt32(1));
            }
            GameRecordValidation.VerifyResult(registration.Registration.Request, result,
                await Checkpoint(connection, transaction, id, token), totals, scores, verify, ingestion?.ScoreVerified == true);
            ingestion = GameRecordValidation.ResultIngestion(verify, ingestion);
            if (ingestion is not null) GameRecordValidation.Ingestion(ingestion);
            var existing = await Result(connection, transaction, id, result.ResultVersion, token);
            if (existing is null)
                GameRecordValidation.NewResultVersion(await Result(connection, transaction, id, null, token), result, verify);
            if (existing is not null)
            {
                if (!GameRecordValidation.Same(existing.Result, result)) throw GameRecordValidation.Invalid("Result version conflict.");
                if (!verify || existing.Verification == "verified")
                {
                    if (ingestion is not null)
                        await UpdateIngestion(connection, transaction, id, ingestion, token);
                    return GameRecordValidation.WithIngestion(existing, ingestion ?? registration.Ingestion)!;
                }
            }
            var stored = new GameStoredResult(result, verify ? "verified" : "imported",
                existing?.FinalizedAt ?? DateTimeOffset.UtcNow, verify ? Guid.NewGuid() : null);
            if (existing is null)
            {
                await Execute(connection, transaction, token, $"""
                    INSERT INTO {Schema}.execution_results(execution_id,result_version,result,verification,finalized_at)
                    VALUES($1,$2,$3::jsonb,$4,$5)
                    """, id, result.ResultVersion, Json(result), stored.Verification, stored.FinalizedAt.UtcDateTime);
                foreach (var participant in GameRecordValidation.ParticipantResults(result))
                    await Execute(connection, transaction, token, $"""
                        INSERT INTO {Schema}.participant_results(execution_id,result_version,player_id,payload)
                        VALUES($1,$2,$3,$4::jsonb)
                        """, id, result.ResultVersion, participant.PlayerId, Json(participant));
            }
            else await Execute(connection, transaction, token, $"""
                UPDATE {Schema}.execution_results SET verification='verified' WHERE execution_id=$1 AND result_version=$2
                """, id, result.ResultVersion);
            if (stored.NotificationId is { } notice)
                await Execute(connection, transaction, token, $"""
                    INSERT INTO {Schema}.result_outbox(execution_id,result_version,notification_id,created_at)
                    VALUES($1,$2,$3,$4)
                    """, id, result.ResultVersion, notice, DateTimeOffset.UtcNow.UtcDateTime);
            await Execute(connection, transaction, token, $"UPDATE {Schema}.executions SET state=$2 WHERE execution_id=$1", id, result.Outcome);
            if (ingestion is not null) await UpdateIngestion(connection, transaction, id, ingestion, token);
            return GameRecordValidation.WithIngestion(stored, ingestion ?? registration.Ingestion)!;
        }, token);

    private static Task<int> UpdateIngestion(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id,
        GameIngestionState ingestion, CancellationToken token) =>
        Execute(connection, transaction, token, $"UPDATE {Schema}.executions SET ingestion=$2::jsonb WHERE execution_id=$1", id, Json(ingestion));

    public Task SetIngestionAsync(Guid executionId, GameIngestionState ingestion, CancellationToken token = default) =>
        Transaction(true, async (connection, transaction) =>
        {
            GameRecordValidation.Ingestion(ingestion);
            if (await UpdateIngestion(connection, transaction, executionId, ingestion, token) != 1)
                throw new ServiceFault(404, "게임 DB에서 실행 기록을 찾을 수 없습니다.");
            return true;
        }, token);

    public ValueTask DisposeAsync() => database.DisposeAsync();

    public Task<GameResultNotification[]> PendingNotificationsAsync(int limit = 100, CancellationToken token = default, bool tournamentOnly = false)
    {
        GameRecordValidation.ListPage(null, 0, limit);
        return Transaction(false, (connection, transaction) => Read<GameResultNotification>(connection, transaction, token, $"""
            SELECT jsonb_build_object('notificationId',o.notification_id,'executionId',o.execution_id,
                'resultVersion',o.result_version,'createdAt',o.created_at)::text
            FROM {Schema}.result_outbox o JOIN {Schema}.executions e USING(execution_id)
                JOIN {Schema}.execution_results r USING(execution_id,result_version)
            WHERE o.delivered_at IS NULL AND e.ingestion->>'status'='complete' AND r.verification='verified'
                AND (NOT $2 OR jsonb_typeof(e.request->'tournament')='object')
            ORDER BY o.created_at,o.notification_id LIMIT $1
            """, limit, tournamentOnly), token);
    }

    public Task AcknowledgeNotificationAsync(GameResultNotification notification, CancellationToken token = default) =>
        Transaction(true, async (connection, transaction) =>
        {
            var registration = await Registration(connection, transaction, notification.ExecutionId, true, token);
            if (registration?.Ingestion?.Status != "complete")
                throw new ServiceFault(409, "결과 기록 검증 상태를 확인하세요.");
            if (await Execute(connection, transaction, token, $"""
                UPDATE {Schema}.result_outbox SET delivered_at=coalesce(delivered_at,now())
                WHERE execution_id=$1 AND result_version=$2 AND notification_id=$3
                """, notification.ExecutionId, notification.ResultVersion, notification.NotificationId) != 1)
                throw new ServiceFault(404, "결과 통지를 찾을 수 없습니다.");
            return true;
        }, token);
}
