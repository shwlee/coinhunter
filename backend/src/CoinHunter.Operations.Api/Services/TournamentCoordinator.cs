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

    public async Task<SourceReference> FreezeSource(Guid id, SourceReference source, string language, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (id == Guid.Empty || language is not ("javascript" or "csharp")) throw new ServiceFault(400, "고정 출전 코드 정보를 확인하세요.");
        return await frozen.EnsureSnapshot(id, source, () => sources.Open(source.SourceKey, language), language);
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
            if (entry.Id != entry.Source.SourceKey || await frozen.Describe(entry.Source.SourceKey, entry.Language) != entry.Source)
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
            catch (Exception error) when (error is ServiceFault or IOException or HttpRequestException or OperationCanceledException)
            {
                logger.LogWarning("Tournament reconciliation will retry ({ErrorType}).", error.GetType().Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }

    public async Task Reconcile(CancellationToken token)
    {
        if (!await store.HasExecutionsAsync(token)) return;
        foreach (var item in await store.PendingAsync(token: token))
        {
            try { await ReconcileAttempt(item, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is ServiceFault or IOException or System.Text.Json.JsonException or InvalidOperationException or OperationCanceledException)
            {
                logger.LogWarning("Tournament execution {Id} will retry ({ErrorType}).", item.ExecutionId, error.GetType().Name);
                await store.ChangeAsync(item.TournamentId, state =>
                {
                    var attempt = TournamentTransitions.Attempt(state, item.ExecutionId);
                    TournamentTransitions.Observe(state, item.ExecutionId, attempt.State, DateTimeOffset.UtcNow.AddSeconds(3),
                        error is ServiceFault fault ? fault.Code : error.GetType().Name);
                    return true;
                }, token);
            }
        }
        // Poll the game outbox separately. A commit whose acknowledgement was
        // lost is still idempotent when the same notice is offered again.
        foreach (var notice in await execution.Notifications(token))
        {
            try { await ConsumeNotice(notice, token); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error) when (error is ServiceFault or IOException or System.Text.Json.JsonException or InvalidOperationException or OperationCanceledException)
            {
                logger.LogWarning("Tournament result notice {Id} remains pending ({ErrorType}).", notice.NotificationId, error.GetType().Name);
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
        var request = await store.ChangeAsync(locator.TournamentId, state =>
        {
            TournamentTransitions.Adopt(state, notice.ExecutionId, record, notice, DateTimeOffset.UtcNow, exact);
            return state.Execution(TournamentTransitions.Attempt(state, notice.ExecutionId));
        }, token);
        // No acknowledgement is sent before the single Operations transaction
        // commits. Replaying after either database's lost response is safe.
        if (record.Ingestion?.ErrorCode != "request-recovery-failed")
            await execution.AcknowledgeExecution(request, token);
        await execution.Acknowledge(notice, token);
    }

    private async Task ReconcileAttempt(TournamentExecutionIndex locator, CancellationToken token)
    {
        var state = await store.GetAsync(locator.TournamentId, token) ?? throw new ServiceFault(404, "대회를 찾을 수 없습니다.");
        var attempt = TournamentTransitions.Attempt(state, locator.ExecutionId);
        if (attempt.State is not ("reserved" or "prepared" or "running" or "awaiting-records" or "cancelling")) return;
        var request = state.Execution(attempt);
        var record = await execution.Record(attempt.ExecutionId, token);
        if (record is not null)
        {
            TournamentTransitions.RequireRecordIdentity(state, attempt, record);
            if (record.Result is { } stored)
            {
                if (stored.Result.Outcome == "finished" &&
                    (stored.Verification == "verified" || record.Ingestion?.ScoreVerified == true))
                {
                    var notice = stored.Verification == "verified" && stored.NotificationId is { } id ?
                        new GameResultNotification(id, attempt.ExecutionId, stored.Result.ResultVersion, stored.FinalizedAt) : null;
                    await store.ChangeAsync(locator.TournamentId, current =>
                        TournamentTransitions.Adopt(current, attempt.ExecutionId, record, notice, DateTimeOffset.UtcNow), token);
                    if (record.Ingestion?.ErrorCode != "request-recovery-failed")
                        await execution.AcknowledgeExecution(request, token);
                    if (notice is not null) await execution.Acknowledge(notice, token);
                    return;
                }
                if (record.Ingestion?.Status is "complete" or "recording-error" or "recording-unverified")
                {
                    await Invalidate(locator, stored.Result.Outcome == "finished" ? "score-record-unrecoverable" : stored.Result.Reason, token);
                    await execution.AcknowledgeExecution(request, token);
                    return;
                }
            }
            if (record.Progress.State == "finished" && record.Ingestion?.Status is "pending" or "retrying")
            {
                await Observe(locator, "awaiting-records", "awaiting-completed-score", token);
                return;
            }
        }

        var view = await execution.View(attempt.ExecutionId, token);
        if (view is null)
        {
            if (attempt.State == "reserved")
            {
                // Requests are durably reserved before any source copy or IPC.
                // A lost prepare reply retries the same physical execution ID.
                await PrepareSources(state, attempt, token);
                view = await execution.Prepare(request, token);
            }
            else
            {
                // A missing running execution is not proof that it is safe to
                // replace. Fence its immutable ID in the execution service.
                await Observe(locator, "cancelling", "execution-not-found", token);
                await execution.Fence(request, token);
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
        if (view.Text("state") == "prepared")
        {
            // Store prepared intent before sending start; redundant start
            // requests are harmless at the host's normal entry point.
            await Observe(locator, "prepared", null, token);
            await execution.Start(request, token);
            await Observe(locator, "running", null, token);
        }
        else if (view.Text("state") == "running") await Observe(locator, "running", null, token);
        else await Observe(locator, attempt.State, view.Text("state"), token);
    }

    private async Task PrepareSources(TournamentState state, TournamentAttempt attempt, CancellationToken token)
    {
        foreach (var participant in attempt.Participants)
        {
            token.ThrowIfCancellationRequested();
            var binding = participant.Tournament!;
            var source = binding.SubmissionId is { } submission ? state.Plan.Submissions.Single(s => s.Id == submission).Source :
                state.Plan.Bots.Single(b => b.Id == binding.BotId).Source;
            await exchange.EnsureSnapshot(participant.Source.SourceKey, participant.Source,
                () => frozen.Open(source.SourceKey, participant.Language), participant.Language);
        }
    }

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
