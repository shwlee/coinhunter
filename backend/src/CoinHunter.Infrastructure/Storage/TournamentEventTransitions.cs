namespace CoinHunter.Infrastructure.Storage;

public static class TournamentEventTransitions
{
    public static TournamentEventSettings Event(TournamentState state) => state.Event ??
        throw new ServiceFault(404, "대회를 찾을 수 없습니다.");

    public static void ValidateSettings(TournamentPlan plan, TournamentEventSettings settings)
    {
        TournamentRecords.Require(settings.Description.Length <= 4000 && settings.OpensAt < plan.SubmissionDeadline &&
            plan.SubmissionDeadline < plan.StartsAt && (settings.Capacity is null || settings.Capacity >= 8),
            "대회 소개, 모집 기간, 시작 시각 및 정원을 확인하세요.");
    }

    public static void RequireDraftRevision(TournamentState state, long revision)
    {
        TournamentRecords.Require(state.EventRevision == revision, "대회 설정이 변경되었습니다. 다시 조회하세요.");
        TournamentRecords.Require(state.Bracket is null && !state.Attempts.Any(a => a.Purpose == "official"), "대진이 확정되었거나 공식 경기가 시작된 대회 설정은 잠겨 있습니다.");
    }

    public static bool Close(TournamentState state, DateTimeOffset now)
    {
        if (state.Event is not { ClosedAt: null } settings || now < state.Plan.SubmissionDeadline ||
            (!settings.Published && state.Plan.Submissions.Length == 0)) return false;
        foreach (var entry in state.Plan.Submissions) state.ConfirmedEntries.TryAdd(entry.EntryId, state.Plan.SubmissionDeadline);
        state.Event = settings with { ClosedAt = now };
        state.EventRevision++;
        return true;
    }

    public static TournamentSubmissionReceipt? Receipt(TournamentState state, Guid userId, Guid requestId, string algorithmId, int revision)
    {
        var previous = state.SubmissionReceipts.SingleOrDefault(r => r.UserId == userId && r.RequestId == requestId);
        if (previous is not null)
            TournamentRecords.Require(previous.Submission.AlgorithmId == algorithmId && previous.Submission.Revision == revision,
                "동일한 제출 요청 ID에 다른 코드가 지정되었습니다.");
        return previous;
    }

    public static void RequireSubmissionOpen(TournamentState state, Guid userId, DateTimeOffset now)
    {
        var settings = Event(state);
        TournamentRecords.Require(settings.Published && settings.ClosedAt is null && now >= settings.OpensAt && now < state.Plan.SubmissionDeadline,
            "현재 대회 참가 신청 기간이 아닙니다.");
        var entry = state.Plan.Entries.SingleOrDefault(e => e.UserId == userId);
        TournamentRecords.Require(entry is null || !state.ConfirmedEntries.ContainsKey(entry.Id), "이미 확정된 출전 코드는 변경할 수 없습니다.");
        TournamentRecords.Require(entry is not null || settings.Capacity is null || state.Plan.Entries.Length < settings.Capacity,
            "대회 참가 정원이 마감되었습니다.");
    }

    public static TournamentSubmissionReceipt? ReuseSubmission(TournamentState state, Guid userId, Guid requestId,
        string algorithmId, int revision, DateTimeOffset now, TournamentSubmissionReceipt? previous = null)
    {
        previous ??= Receipt(state, userId, requestId, algorithmId, revision);
        if (previous is not null)
        {
            TournamentRecords.Require(previous.UserId == userId && previous.RequestId == requestId &&
                previous.Submission.AlgorithmId == algorithmId && previous.Submission.Revision == revision,
                "동일한 제출 요청 ID에 다른 코드가 지정되었습니다.");
            return previous;
        }
        RequireSubmissionOpen(state, userId, now);
        var entry = state.Plan.Entries.SingleOrDefault(e => e.UserId == userId);
        var current = entry is null ? null : state.Plan.Submissions.SingleOrDefault(s => s.EntryId == entry.Id);
        if (current is null || current.AlgorithmId != algorithmId || current.Revision != revision) return null;

        // Bind the new request ID to the existing receipt. A later retry must
        // still refer to this version even if the user has since replaced it.
        var receipt = new TournamentSubmissionReceipt(requestId, userId, current);
        if (!state.SubmissionReceipts.Any(r => r.UserId == userId && r.Submission.Id == current.Id))
            state.SubmissionReceipts.Add(receipt);
        return receipt;
    }

    public static TournamentSubmissionReceipt Submit(TournamentState state, Guid userId, string nickname, Guid requestId,
        Guid submissionId, string algorithmId, int revision, string name, string language, CoinHunter.Contracts.SourceReference source, DateTimeOffset now,
        TournamentSubmissionReceipt? previousReceipt = null)
    {
        var previous = ReuseSubmission(state, userId, requestId, algorithmId, revision, now, previousReceipt);
        if (previous is not null) return previous;
        var entry = state.Plan.Entries.SingleOrDefault(e => e.UserId == userId) ?? new(Guid.NewGuid(), userId, nickname);
        var order = Math.Max(state.LastSubmissionOrder, state.SubmissionReceipts.Select(r => r.Submission.SubmissionOrder)
            .Concat(state.Plan.Submissions.Select(s => s.SubmissionOrder)).DefaultIfEmpty().Max()) + 1;
        var submission = new TournamentSubmission(submissionId, entry.Id, algorithmId, revision, name, language, source, now, order);
        var plan = state.Plan with { Entries = [.. state.Plan.Entries.Where(e => e.Id != entry.Id), entry],
            Submissions = [.. state.Plan.Submissions.Where(s => s.EntryId != entry.Id), submission] };
        TournamentRecords.Validate(plan);
        state.Plan = plan;
        state.LastSubmissionOrder = order;
        var receipt = new TournamentSubmissionReceipt(requestId, userId, submission);
        state.SubmissionReceipts.Add(receipt);
        return receipt;
    }

    public static void Confirm(TournamentState state, Guid userId, Guid submissionId, DateTimeOffset now)
    {
        var entry = state.Plan.Entries.SingleOrDefault(e => e.UserId == userId);
        if (entry is null || !state.Plan.Submissions.Any(s => s.Id == submissionId && s.EntryId == entry.Id))
            throw new ServiceFault(409, "현재 제출한 출전 코드를 확인하세요.");
        if (state.ConfirmedEntries.ContainsKey(entry.Id)) return;
        Close(state, now);
        if (state.ConfirmedEntries.ContainsKey(entry.Id)) return;
        RequireSubmissionOpen(state, userId, now);
        state.ConfirmedEntries.Add(entry.Id, now);
    }
}
