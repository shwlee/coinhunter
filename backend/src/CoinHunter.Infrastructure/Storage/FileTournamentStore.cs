using System.Text.Json.Nodes;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace CoinHunter.Infrastructure.Storage;

public sealed class FileTournamentStore : ITournamentStore, IDisposable
{
    private readonly string root;
    private readonly FileStream lease;
    private readonly SemaphoreSlim gate = new(1);
    private readonly TournamentReadFailures failures;

    public FileTournamentStore(string directory, ILogger? logger = null)
    {
        failures = new(logger);
        root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        lease = new FileStream(Path.Combine(root, ".writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    private string PathFor(Guid id) => Path.Combine(root, id.ToString("N") + ".json");
    private async Task<TournamentState?> Load(Guid id, CancellationToken token)
    {
        if (!File.Exists(PathFor(id))) return null;
        var state = TournamentRecords.ReadState(id, await File.ReadAllTextAsync(PathFor(id), token));
        if (await ArchiveRetiredSubmissions(state, token)) await Save(state);
        return state;
    }
    private async Task<TournamentState?> LoadForScan(Guid id, CancellationToken token)
    {
        try
        {
            var state = await Load(id, token);
            if (state is not null) failures.Recovered(id);
            return state;
        }
        catch (Exception error) when (TournamentReadFailures.IsRecordFailure(error))
        {
            failures.Report(id, error);
            return null;
        }
    }
    private Task Save(TournamentState state) => AtomicFile.Json(PathFor(state.Plan.Id), JsonNode.Parse(TournamentRecords.Json(state))!);
    private string SubmissionPath(string directory, Guid tournament, Guid user) =>
        Path.Combine(root, directory, tournament.ToString("N"), user.ToString("N") + ".json");

    private async Task<Dictionary<Guid, T>> ReadSubmissionIndex<T>(string path, CancellationToken token) =>
        File.Exists(path) ? TournamentRecords.Read<Dictionary<Guid, T>>(await File.ReadAllTextAsync(path, token)) : [];

    private async Task<bool> ArchiveRetiredSubmissions(TournamentState state, CancellationToken token)
    {
        var groups = state.SubmissionReceipts.GroupBy(r => (r.UserId, r.Submission.Id)).ToArray();
        var retired = groups.Where(g => !TournamentRecords.CurrentSubmission(state, g.First()) || g.Count() > 1).ToArray();
        if (retired.Length == 0) return false;
        state.LastSubmissionOrder = Math.Max(state.LastSubmissionOrder,
            state.SubmissionReceipts.Max(r => r.Submission.SubmissionOrder));
        foreach (var user in retired.GroupBy(g => g.Key.UserId))
        {
            var historyPath = SubmissionPath("submission-history", state.Plan.Id, user.Key);
            var aliasPath = SubmissionPath("submission-aliases", state.Plan.Id, user.Key);
            var history = await ReadSubmissionIndex<TournamentSubmissionReceipt>(historyPath, token);
            var aliases = await ReadSubmissionIndex<Guid>(aliasPath, token);
            foreach (var group in user)
            {
                var canonical = group.First();
                foreach (var duplicate in group.Skip(1)) aliases[duplicate.RequestId] = canonical.Submission.Id;
                if (!TournamentRecords.CurrentSubmission(state, canonical))
                {
                    history.TryAdd(canonical.Submission.Id, canonical);
                    state.SubmissionReceipts.Remove(canonical);
                }
                foreach (var duplicate in group.Skip(1)) state.SubmissionReceipts.Remove(duplicate);
            }
            // History only contains already committed receipts. Both sidecars
            // are saved before compacting the aggregate, so retries survive a
            // crash at any point and no uncommitted new submission is exposed.
            await AtomicFile.Json(historyPath, JsonSerializer.SerializeToNode(history, CoinHunter.Contracts.Protocol.JsonOptions)!);
            await AtomicFile.Json(aliasPath, JsonSerializer.SerializeToNode(aliases, CoinHunter.Contracts.Protocol.JsonOptions)!);
        }
        return true;
    }

    public Task<TournamentSubmission?> FindSubmissionVersionAsync(Guid tournamentId, Guid userId, string algorithmId, int revision,
        string language, string sourceHash, CancellationToken token = default) => Locked(async () =>
        {
            var state = await Load(tournamentId, token) ?? throw new ServiceFault(404, "대회를 찾을 수 없습니다.");
            var history = await ReadSubmissionIndex<TournamentSubmissionReceipt>(SubmissionPath("submission-history", tournamentId, userId), token);
            return state.SubmissionReceipts.Where(r => r.UserId == userId).Concat(history.Values)
                .Where(r => TournamentRecords.SameVersion(r, algorithmId, revision, language, sourceHash))
                .MaxBy(r => r.Submission.SubmissionOrder)?.Submission;
        }, token);
    private async Task<T> Locked<T>(Func<Task<T>> action, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try { return await action(); }
        finally { gate.Release(); }
    }
    private IEnumerable<Guid> Ids() => Directory.EnumerateFiles(root, "*.json")
        .Select(path => Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) ? id : Guid.Empty)
        .Where(id => id != Guid.Empty);

    public Task CreateAsync(TournamentPlan plan, CancellationToken token = default, TournamentEventSettings? eventSettings = null) => Locked(async () =>
    {
        TournamentRecords.Validate(plan);
        var existing = await Load(plan.Id, token);
        if (existing is not null)
        {
            TournamentRecords.Require(TournamentRecords.Json(existing.Plan) == TournamentRecords.Json(plan), "대회 ID가 이미 사용되었습니다.");
            return true;
        }
        if (eventSettings is not null) TournamentEventTransitions.ValidateSettings(plan, eventSettings);
        await Save(new(plan) { Event = eventSettings });
        return true;
    }, token);

    public Task<TournamentState?> GetAsync(Guid tournamentId, CancellationToken token = default) =>
        Locked(() => Load(tournamentId, token), token);

    public Task<TournamentState[]> ListAsync(CancellationToken token = default) => Locked(async () =>
    {
        var results = new List<TournamentState>();
        foreach (var id in Ids()) if (await LoadForScan(id, token) is { } state) results.Add(state);
        return results.ToArray();
    }, token);

    public async Task<Guid[]> DueRegistrationsAsync(DateTimeOffset now, CancellationToken token = default) =>
        (await ListAsync(token)).Where(s => s.Event is { ClosedAt: null } settings && (settings.Published || s.Plan.Submissions.Length > 0) &&
            s.Plan.SubmissionDeadline <= now).Select(s => s.Plan.Id).ToArray();

    public async Task<Guid[]> QualificationCandidatesAsync(DateTimeOffset now, CancellationToken token = default) =>
        (await ListAsync(token)).Where(s => s.Event?.ClosedAt is not null && s.Plan.Submissions.Length > 64 &&
            s.Plan.StartsAt <= now && s.Bracket is null && s.Qualification is null).Select(s => s.Plan.Id).ToArray();

    public async Task<Guid[]> MainRoundCandidatesAsync(DateTimeOffset now, CancellationToken token = default) =>
        (await ListAsync(token)).Where(s => TournamentMainRounds.CanSchedule(s, now)).Select(s => s.Plan.Id).ToArray();

    private string BannerPath => Path.Combine(root, "home-banner.json");
    public Task<TournamentBanner?> GetBannerAsync(CancellationToken token = default) => Locked(async () =>
    {
        if (!File.Exists(BannerPath)) return null;
        var value = await AtomicFile.Read(BannerPath, new JsonObject());
        return value["banner"]?.Deserialize<TournamentBanner>(CoinHunter.Contracts.Protocol.JsonOptions);
    }, token);

    public Task SetBannerAsync(TournamentBanner? banner, CancellationToken token = default) => Locked(async () =>
    {
        if (banner is not null) TournamentRecords.Require((await Load(banner.TournamentId, token))?.Event?.Published == true,
            "게시된 대회에 배너를 연결하세요.");
        await AtomicFile.Json(BannerPath, new JsonObject { ["banner"] = JsonSerializer.SerializeToNode(banner, CoinHunter.Contracts.Protocol.JsonOptions) });
        return true;
    }, token);

    public Task<TournamentExecutionIndex?> FindExecutionAsync(Guid executionId, CancellationToken token = default) =>
        Locked(async () =>
        {
            foreach (var id in Ids())
                if ((await LoadForScan(id, token))?.Attempts.SingleOrDefault(a => a.ExecutionId == executionId) is { } attempt)
                    return TournamentRecords.Index(id, attempt);
            return null;
        }, token);

    public Task<TournamentExecutionIndex[]> PendingAsync(int limit = 32, CancellationToken token = default, Guid[]? excludedTournaments = null) =>
        Locked(async () =>
        {
            var pending = new List<(TournamentExecutionIndex Index, DateTimeOffset Reserved, bool WaitingTest)>();
            foreach (var id in Ids())
                if (excludedTournaments?.Contains(id) != true && await LoadForScan(id, token) is { } state)
                    pending.AddRange(state.Attempts.Where(a => (TournamentRecords.Pending(a) || TournamentRecords.PendingFinalization(a)) &&
                        (a.RetryAfter is null || a.RetryAfter <= DateTimeOffset.UtcNow))
                        .Select(a => (TournamentRecords.Index(id, a), a.ReservedAt, a.Purpose == "test" && a.State == "reserved")));
            return pending.OrderBy(p => p.WaitingTest).ThenBy(p => p.Index.RetryAfter).ThenBy(p => p.Reserved).ThenBy(p => p.Index.ExecutionId)
                .Take(Math.Clamp(limit, 1, 200)).Select(p => p.Index).ToArray();
        }, token);

    public Task<bool> HasExecutionsAsync(CancellationToken token = default) => Locked(async () =>
    {
        foreach (var id in Ids())
            if ((await LoadForScan(id, token))?.Attempts.Count > 0) return true;
        return false;
    }, token);

    public Task<(TournamentState State, TournamentSubmissionReceipt? Receipt)> ChangeSubmissionAsync(Guid tournamentId, Guid userId,
        Guid requestId, Func<TournamentState, TournamentSubmissionReceipt?, TournamentSubmissionReceipt?> change, CancellationToken token = default) =>
        Locked(async () =>
        {
            var state = await Load(tournamentId, token) ?? throw new ServiceFault(404, "대회를 찾을 수 없습니다.");
            var aliasPath = SubmissionPath("submission-aliases", tournamentId, userId);
            var aliases = await ReadSubmissionIndex<Guid>(aliasPath, token);
            var history = await ReadSubmissionIndex<TournamentSubmissionReceipt>(SubmissionPath("submission-history", tournamentId, userId), token);
            var receipts = state.SubmissionReceipts.Where(r => r.UserId == userId).Concat(history.Values)
                .DistinctBy(r => r.Submission.Id).ToArray();
            var previous = receipts.SingleOrDefault(r => r.RequestId == requestId);
            if (previous is null && aliases.TryGetValue(requestId, out var submissionId))
            {
                var canonical = receipts.Single(r => r.Submission.Id == submissionId);
                previous = canonical with { RequestId = requestId };
            }
            int count = state.SubmissionReceipts.Count;
            var receipt = change(state, previous);
            bool newSubmission = state.SubmissionReceipts.Count != count;
            bool newAlias = receipt is not null && previous is null && !newSubmission;
            if (newAlias) aliases.Add(requestId, receipt!.Submission.Id);
            if (newAlias)
                await AtomicFile.Json(aliasPath, JsonSerializer.SerializeToNode(aliases, CoinHunter.Contracts.Protocol.JsonOptions)!);
            if (newSubmission)
            {
                await ArchiveRetiredSubmissions(state, token);
                state.Revision++;
                await Save(state);
            }
            return (state, receipt);
        }, token);

    public Task<T> ChangeAsync<T>(Guid tournamentId, Func<TournamentState, T> change, CancellationToken token = default) =>
        Locked(async () =>
        {
            var state = await Load(tournamentId, token) ?? throw new ServiceFault(404, "대회를 찾을 수 없습니다.");
            var original = TournamentRecords.Json(state);
            var ids = state.Attempts.Select(a => a.ExecutionId).ToHashSet();
            var result = change(state);
            if (TournamentRecords.Json(state) == original) return result;
            var added = state.Attempts.Where(a => !ids.Contains(a.ExecutionId)).Select(a => a.ExecutionId).ToHashSet();
            TournamentRecords.Unique(state.Attempts.Select(a => a.ExecutionId));
            if (added.Count > 0)
                foreach (var other in Ids().Where(id => id != tournamentId))
                    if (await LoadForScan(other, token) is { } otherState)
                        TournamentRecords.Require(otherState.Attempts.All(a => !added.Contains(a.ExecutionId)),
                            "실행 ID가 다른 대회에 이미 등록되었습니다.");
            state.Revision++;
            await Save(state);
            return result;
        }, token);

    public void Dispose() { lease.Dispose(); gate.Dispose(); }
}
