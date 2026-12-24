using System.Text.Json.Nodes;
using System.Text.Json;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Operations.Api.Services;

// The scheduler in later tournament stages queues immutable attempts here.
// Only Operations owns official attempts, result adoption and slot assignments.
public sealed class TournamentCoordinator(ITournamentStore store, ITournamentExecutionGateway execution,
    StorageSettings settings, ISourceStore sources, GameContent content, IConfiguration configuration, ILogger<TournamentCoordinator> logger) : BackgroundService
{
    private readonly FileSourceStore frozen = new(Path.Combine(settings.DataRoot, "tournament-sources"), preserveLanguageExtension: true);
    private readonly FileSourceStore exchange = new(settings.ExchangeRoot);
    private readonly int maxRetries = Math.Clamp(configuration.GetValue("Backend:Tournaments:AutomaticRecoveryRetries", 1), 0, 3);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, DateTimeOffset> executionReadRetries = new();
    private readonly SemaphoreSlim[] startGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();

    private SemaphoreSlim StartGate(Guid tournamentId) => startGates[(uint)tournamentId.GetHashCode() % (uint)startGates.Length];

    public async Task<T> ChangeStartControl<T>(Guid tournamentId, Func<TournamentState, T> change, CancellationToken token)
    {
        var gate = StartGate(tournamentId);
        await gate.WaitAsync(token);
        try { return await store.ChangeAsync(tournamentId, change, token); }
        finally { gate.Release(); }
    }

    public async Task<SourceReference> FreezeSource(Guid id, SourceReference source, string language, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (id == Guid.Empty || language is not ("javascript" or "csharp")) throw new ServiceFault(400, "고정 출전 코드 정보를 확인하세요.");
        return await frozen.EnsureSnapshot(id, source, () => sources.Open(source.SourceKey, language), language);
    }

    public async Task<SourceReference> FreezeBot(Guid id, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var bytes = System.Text.Encoding.UTF8.GetBytes(content.Value.Text("example"));
        var source = new SourceReference { SourceKey = id, ByteLength = bytes.Length,
            Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant() };
        return await frozen.EnsureSnapshot(id, source, () => new MemoryStream(bytes, writable: false), "javascript");
    }

    public async Task Create(TournamentPlan plan, CancellationToken token = default)
    {
        await ValidatePlanInputs(plan, token);
        await store.CreateAsync(plan, token);
    }

    public async Task<long> Configure(TournamentPlan plan, long expectedRevision, CancellationToken token = default)
    {
        await ValidatePlanInputs(plan, token);
        return await store.ChangeAsync(plan.Id, state => TournamentTransitions.Configure(state, plan, expectedRevision), token);
    }

    private async Task ValidatePlanInputs(TournamentPlan plan, CancellationToken token)
    {
        // Verify the immutable, separately retained tournament copies before
        // making a plan visible to a future scheduler.
        foreach (var entry in plan.Submissions.Select(s => (s.Id, s.Source, s.Language))
            .Concat(plan.Bots.Select(b => (b.Id, b.Source, b.Language))))
        {
            token.ThrowIfCancellationRequested();
            if (await frozen.Describe(entry.Source.SourceKey, entry.Language) != entry.Source)
                throw new ServiceFault(409, "대회 고정 출전 코드가 일치하지 않습니다.");
        }
        foreach (var assignment in plan.Maps)
        {
            var map = JsonSerializer.SerializeToNode(assignment.Map, Protocol.JsonOptions)!.AsObject();
            map["schemaVersion"] = 1; map["name"] = "Tournament snapshot"; map["description"] = "";
            MapRules.Validate(map, content, true);
        }
    }

    public Task<TournamentAttempt> Queue(Guid tournamentId, Guid fixtureId, Guid requestId, string purpose,
        CancellationToken token = default) => store.ChangeAsync(tournamentId,
        state => TournamentTransitions.Reserve(state, fixtureId, requestId, purpose, DateTimeOffset.UtcNow), token);

    public Task<TournamentAttempt> ReplayForTiming(Guid tournamentId, Guid executionId, Guid requestId, Guid[] tiedEntries,
        CancellationToken token = default) => store.ChangeAsync(tournamentId,
        state => TournamentTransitions.ReplayForTiming(state, executionId, requestId, tiedEntries, DateTimeOffset.UtcNow), token);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Reconcile(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                logger.LogWarning("Tournament reconciliation will retry ({ErrorType}).", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    public async Task Reconcile(CancellationToken token)
    {
        await CloseDueRegistrations(token);
        await ScheduleQualifications(token);
        await ScheduleMainRounds(token);
        if (!await store.HasExecutionsAsync(token)) return;
        var now = DateTimeOffset.UtcNow;
        foreach (var retry in executionReadRetries)
            if (retry.Value <= now) executionReadRetries.TryRemove(retry.Key, out _);
        foreach (var item in await store.PendingAsync(token: token, excludedTournaments: executionReadRetries.Keys.ToArray()))
        {
            if (executionReadRetries.TryGetValue(item.TournamentId, out var retryAfter) && retryAfter > DateTimeOffset.UtcNow) continue;
            try { await ReconcileAttempt(item, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogWarning("Tournament execution {Id} will retry ({ErrorType}).", item.ExecutionId, error.GetType().Name);
                try
                {
                    await store.ChangeAsync(item.TournamentId, state =>
                    {
                        var attempt = TournamentTransitions.Attempt(state, item.ExecutionId);
                        string reason = error is ServiceFault fault ? fault.Code : error.GetType().Name;
                        TournamentTransitions.Observe(state, item.ExecutionId, attempt.State, DateTimeOffset.UtcNow.AddSeconds(3),
                            reason, connectionFailure: true);
                        TournamentTransitions.RetryFinalization(state, item.ExecutionId, DateTimeOffset.UtcNow.AddSeconds(3), reason);
                        return true;
                    }, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception storageError)
                {
                    // A damaged aggregate may have many pending execution refs.
                    // Release the next polling batch to other tournaments.
                    executionReadRetries[item.TournamentId] = DateTimeOffset.UtcNow.AddSeconds(3);
                    logger.LogWarning("Tournament execution {Id} retry state could not be persisted ({ErrorType}).", item.ExecutionId, storageError.GetType().Name);
                }
            }
        }
        // Poll the game outbox separately. A commit whose acknowledgement was
        // lost is still idempotent when the same notice is offered again.
        foreach (var notice in await execution.Notifications(token))
        {
            if (notice is null)
            {
                logger.LogWarning("Tournament result notification was empty.");
                continue;
            }
            try { await ConsumeNotice(notice, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogWarning("Tournament result notice {Id} remains pending ({ErrorType}).", notice.NotificationId, error.GetType().Name);
            }
        }
    }

    private async Task CloseDueRegistrations(CancellationToken token)
    {
        Guid[] due;
        try { due = await store.DueRegistrationsAsync(DateTimeOffset.UtcNow, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogWarning("Tournament registration scan will retry ({ErrorType}).", error.GetType().Name);
            return;
        }
        foreach (var id in due)
        {
            try { await store.ChangeAsync(id, state => TournamentEventTransitions.Close(state, DateTimeOffset.UtcNow), token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogWarning("Tournament {Id} registration closure will retry ({ErrorType}).", id, error.GetType().Name);
            }
        }
    }

    private async Task ScheduleQualifications(CancellationToken token)
    {
        Guid[] events;
        try { events = await store.QualificationCandidatesAsync(DateTimeOffset.UtcNow, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogWarning("Qualification scheduling scan will retry ({ErrorType}).", error.GetType().Name);
            return;
        }
        foreach (var id in events)
        {
            try
            {
                await store.ChangeAsync(id, current =>
                {
                    // The execution host enforces the actual resource and game
                    // limits. Keep only a small batch of durable reservations
                    // in flight while the host accepts available work.
                    TournamentCompetition.ScheduleQualification(current, DateTimeOffset.UtcNow, reservationWindow: Protocol.MaxConcurrentGames);
                    return true;
                }, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogWarning("Tournament {Id} qualification scheduling will retry ({ErrorType}).", id, error.GetType().Name);
            }
        }
    }

    private async Task ScheduleMainRounds(CancellationToken token)
    {
        Guid[] events;
        try { events = await store.MainRoundCandidatesAsync(DateTimeOffset.UtcNow, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error)
        {
            logger.LogWarning("Main round scheduling scan will retry ({ErrorType}).", error.GetType().Name);
            return;
        }
        foreach (var id in events)
        {
            try
            {
                await store.ChangeAsync(id, state =>
                {
                    TournamentMainRounds.Schedule(state, DateTimeOffset.UtcNow, Protocol.MaxConcurrentGames);
                    return true;
                }, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                logger.LogWarning("Tournament {Id} main round scheduling will retry ({ErrorType}).", id, error.GetType().Name);
            }
        }
    }

    internal async Task ConsumeNotice(GameResultNotification notice, CancellationToken token)
    {
        var locator = await store.FindExecutionAsync(notice.ExecutionId, token);
        if (locator is null) throw new ServiceFault(409, "대회 운영 DB에 없는 실행 통지입니다.");
        var record = await execution.Record(notice.ExecutionId, token) ?? throw new ServiceFault(503, "게임 DB 결과를 기다리고 있습니다.");
        var exact = record.Result?.Result.ResultVersion == notice.ResultVersion ? record.Result :
            await execution.Result(notice.ExecutionId, notice.ResultVersion, token);
        if (exact is null) throw new ServiceFault(503, "지정된 결과 버전을 기다리고 있습니다.");
        await ChangeStartControl(locator.TournamentId, state =>
            TournamentTransitions.Adopt(state, notice.ExecutionId, record, notice, DateTimeOffset.UtcNow, exact), token);
        // No acknowledgement is sent before the single Operations transaction
        // commits. Replaying after either database's lost response is safe.
        await execution.Acknowledge(notice, token);
    }

    private async Task ReconcileAttempt(TournamentExecutionIndex locator, CancellationToken token)
    {
        var state = await store.GetAsync(locator.TournamentId, token) ?? throw new ServiceFault(404, "대회를 찾을 수 없습니다.");
        var attempt = TournamentTransitions.Attempt(state, locator.ExecutionId);
        if (attempt.State is not ("reserved" or "prepared" or "running" or "awaiting-records" or "cancelling"))
        {
            if (attempt.CleanupConfirmed && !attempt.FinalizationComplete) await FinalizeAttempt(state, attempt, token);
            return;
        }
        bool mainReview = attempt.Purpose == "official" &&
            state.Plan.Fixtures.Any(f => f.Id == attempt.FixtureId && f.Kind != "qualifier") &&
            TournamentMainRounds.RequiresReview(state);
        var request = state.Execution(attempt);
        string fenceReason = attempt.Purpose == "test" && state.RecoveryEvents.Any(e => e.ExecutionId == attempt.ExecutionId && e.Kind == "test-cancelled")
            ? "user-stopped" : "server-shutdown";
        var record = await execution.Record(attempt.ExecutionId, token);
        if (record is not null)
        {
            try { TournamentTransitions.RequireRecordIdentity(state, attempt, record); }
            catch (ServiceFault fault) when (fault.Code == "tournament_execution_mismatch")
            {
                await RequestReview(locator, fault.Code, fenceRequired: false, token);
                return;
            }
            if (record.Result is { } stored)
            {
                if (stored.Result.Outcome == "finished" &&
                    (stored.Verification == "verified" || record.Ingestion?.ScoreVerified == true))
                {
                    var notice = stored.Verification == "verified" && stored.NotificationId is { } id ?
                        new GameResultNotification(id, attempt.ExecutionId, stored.Result.ResultVersion, stored.FinalizedAt) : null;
                    await ChangeStartControl(locator.TournamentId, current =>
                        TournamentTransitions.Adopt(current, attempt.ExecutionId, record, notice, DateTimeOffset.UtcNow), token);
                    if (notice is not null) await execution.Acknowledge(notice, token);
                    return;
                }
                if (record.Ingestion?.Status is "complete" or "recording-error" or "recording-unverified")
                {
                    await Invalidate(locator, stored.Result.Outcome == "finished" ? "score-record-unrecoverable" : stored.Result.Reason, token);
                    return;
                }
            }
            if (record.Progress.State == "finished" && record.Ingestion?.Status is "pending" or "retrying")
            {
                await Observe(locator, "awaiting-records", "awaiting-completed-score", token);
                return;
            }
        }

        JsonObject? view;
        try { view = await execution.View(attempt.ExecutionId, token); }
        catch (ServiceFault fault) when (fault.Code == Protocol.ExecutionRecoveryQuarantinedCode)
        {
            await RequestReview(locator, fault.Code, fenceRequired: false, token);
            return;
        }
        if (view is null)
        {
            if (attempt.State == "reserved" && record is null)
            {
                if (mainReview)
                {
                    await Observe(locator, attempt.State, "result-review", token);
                    return;
                }
                // Requests are durably reserved before any source copy or IPC.
                // A lost prepare reply retries the same physical execution ID.
                try { await PrepareSources(state, attempt, token); }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException or
                    ServiceFault { Status: 400 or 404 or 409 })
                {
                    await RequestReview(locator, "frozen-source-unavailable", fenceRequired: true, token);
                    return;
                }
                try { view = await execution.Prepare(request, token); }
                catch (ServiceFault fault) when (fault.Status == 429 && fault.Code == Protocol.AdmissionRejectedCode)
                {
                    await store.ChangeAsync(locator.TournamentId, current =>
                    {
                        TournamentTransitions.Observe(current, attempt.ExecutionId, "reserved", DateTimeOffset.UtcNow.AddSeconds(3),
                            "resource-waiting");
                        return true;
                    }, token);
                    return;
                }
                catch (ServiceFault fault) when (fault.Code == Protocol.AdmissionRejectedCode && fault.Status is 400 or 404 or 409)
                {
                    await RequestReview(locator, "execution-admission-rejected", fenceRequired: true, token);
                    return;
                }
            }
            else
            {
                // A missing running execution is not proof that it is safe to
                // replace. Fence its immutable ID in the execution service.
                await Observe(locator, "cancelling", "execution-not-found", token);
                await Fence(locator, request, token, fenceReason);
                return;
            }
        }
        if (view.Bool("resultFinalized"))
        {
            if (record?.Ingestion?.Status == "recording-error")
                await Invalidate(locator, "recording-unrecoverable", token);
            else
                await Observe(locator, "awaiting-records", "awaiting-game-db", token);
            return;
        }
        if (view.Text("state") == "cleanup-unconfirmed")
        {
            await RequestReview(locator, "resource-cleanup-unconfirmed", fenceRequired: false, token);
            return;
        }
        if (attempt.State == "cancelling")
        {
            await Fence(locator, request, token, fenceReason);
            return;
        }
        if (view.Text("state") == "prepared")
        {
            var gate = StartGate(locator.TournamentId);
            await gate.WaitAsync(token);
            try
            {
                // The view may have been in flight when an administrator
                // cancelled the trial or a result entered review. Reserve the
                // start decision against current durable state, not that view.
                var decision = await store.ChangeAsync(locator.TournamentId, current =>
                {
                    var latest = TournamentTransitions.Attempt(current, attempt.ExecutionId);
                    if (latest.State == "cancelling")
                        return (Start: false, Fence: true, Reason: latest.Purpose == "test" &&
                            current.RecoveryEvents.Any(e => e.ExecutionId == latest.ExecutionId && e.Kind == "test-cancelled")
                                ? "user-stopped" : "server-shutdown");
                    if (latest.State is not ("reserved" or "prepared" or "running"))
                        return (Start: false, Fence: false, Reason: "server-shutdown");
                    if (latest.Purpose == "official" &&
                        current.Plan.Fixtures.Any(f => f.Id == latest.FixtureId && f.Kind != "qualifier") &&
                        TournamentMainRounds.RequiresReview(current))
                    {
                        TournamentTransitions.RequestReview(current, latest.ExecutionId, "result-review", fenceRequired: true);
                        return (Start: false, Fence: true, Reason: "server-shutdown");
                    }
                    TournamentTransitions.Observe(current, latest.ExecutionId, "prepared", DateTimeOffset.UtcNow.AddSeconds(1));
                    return (Start: true, Fence: false, Reason: "server-shutdown");
                }, token);
                if (decision.Fence) await Fence(locator, request, token, decision.Reason);
                if (!decision.Start) return;
                await execution.Start(request, token);
                await Observe(locator, "running", null, token);
            }
            finally { gate.Release(); }
        }
        else if (view.Text("state") == "running") await Observe(locator, "running", null, token);
        else await Observe(locator, attempt.State, view.Text("state"), token);
    }

    private async Task PrepareSources(TournamentState state, TournamentAttempt attempt, CancellationToken token)
    {
        var sources = state.FrozenSources(attempt);
        for (int i = 0; i < attempt.Participants.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var participant = attempt.Participants[i];
            var source = sources[i];
            await exchange.EnsureSnapshot(participant.Source.SourceKey, participant.Source,
                () => frozen.Open(source.SourceKey, participant.Language), participant.Language);
        }
    }

    private async Task Fence(TournamentExecutionIndex locator, ExecutionRequest request, CancellationToken token, string reason)
    {
        try { await execution.Fence(request, token, reason); }
        catch (ServiceFault fault) when (fault.Status is 400 or 409 || fault.Code == Protocol.ExecutionRecoveryQuarantinedCode)
        {
            await RequestReview(locator, "execution-fence-rejected", fenceRequired: false, token);
        }
    }

    private async Task FinalizeAttempt(TournamentState state, TournamentAttempt attempt, CancellationToken token)
    {
        var request = state.Execution(attempt);
        var record = await execution.Record(attempt.ExecutionId, token);
        if (record is not null) TournamentTransitions.RequireRecordIdentity(state, attempt, record);
        if (record?.Ingestion?.ErrorCode != "request-recovery-failed") await execution.AcknowledgeExecution(request, token);
        foreach (var player in attempt.Participants)
        {
            token.ThrowIfCancellationRequested();
            SourceReference actual;
            try { actual = await exchange.Describe(player.Source.SourceKey, player.Language); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if (actual != player.Source)
            {
                logger.LogWarning("Tournament exchange file {Key} differs from the reserved source and was retained.", player.Source.SourceKey);
                continue;
            }
            await exchange.Delete(player.Source.SourceKey, player.Language);
        }
        await store.ChangeAsync(state.Plan.Id, current =>
        {
            TournamentTransitions.Finalized(current, attempt.ExecutionId);
            return true;
        }, token);
    }

    private Task RequestReview(TournamentExecutionIndex locator, string reason, bool fenceRequired, CancellationToken token) =>
        store.ChangeAsync(locator.TournamentId, state =>
        {
            TournamentTransitions.RequestReview(state, locator.ExecutionId, reason, fenceRequired);
            return true;
        }, token);

    private Task Observe(TournamentExecutionIndex locator, string status, string? reason, CancellationToken token) =>
        store.ChangeAsync(locator.TournamentId, state =>
        {
            TournamentTransitions.Observe(state, locator.ExecutionId, status, DateTimeOffset.UtcNow.AddSeconds(1), reason);
            return true;
        }, token);

    private Task Invalidate(TournamentExecutionIndex locator, string reason, CancellationToken token) =>
        store.ChangeAsync(locator.TournamentId, state =>
            TournamentTransitions.Invalidate(state, locator.ExecutionId, reason, DateTimeOffset.UtcNow, maxRetries, cleanupConfirmed: true), token);
}
