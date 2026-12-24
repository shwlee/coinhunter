using System.Security.Cryptography;
using System.Text;

namespace CoinHunter.Infrastructure.Storage;

public sealed record TournamentMapRequirement(string Round, int Regular, int Tiebreak, int RegularAssigned, int TiebreakAssigned)
{
    public bool Complete => RegularAssigned == Regular && TiebreakAssigned >= Tiebreak;
}

public sealed record TournamentQualificationRank(Guid EntryId, int Rank, int Score, bool Selected,
    long? TimingNs, long? SubmissionOrder, TournamentResultReference Result, string? InitializationFailure = null);
public sealed record TournamentQualificationSelection(TournamentQualificationRank[] Rankings);
public sealed record TournamentQualificationProgress(int Total, int Waiting, int Active, int Completed, int NeedsReview,
    Guid[] MissingTiming, Guid[] RetryableEntries, TournamentQualificationSelection? Selection);
public sealed record TournamentBracketConfirmation(uint Seed, DateTimeOffset ConfirmedAt);
public sealed record TournamentBracketLayout(TournamentGroup[] Groups, TournamentSlot[] Slots, TournamentFixture[] Fixtures);

// Qualification and the immutable regular bracket are independent of the
// main-round scheduler and decision-match allocations.
public static class TournamentCompetition
{
    private const int QualifierLimit = 64;
    private static readonly string[] Characters = ["pengko", "nyangtami", "dino", "lumi"];

    private sealed record RoundShape(string Kind, int Groups, int Advance, int Legs);
    private sealed record QualifierResult(Guid EntryId, int Score, long? TimingNs, long SubmissionOrder,
        TournamentResultReference Result, string? InitializationFailure);

    private static Guid Id(Guid tournament, string part) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{tournament:D}/{part}"))[..16]);

    private static RoundShape[] Shape(int count)
    {
        if (count < 8) return [];
        if (count == 8) return [new("quarterfinal", 2, 2, 2), new("semifinal", 1, 2, 3), new("final", 1, 0, 3)];
        if (count <= 16) return [new("quarterfinal", 4, 1, 2), new("semifinal", 1, 2, 3), new("final", 1, 0, 3)];
        if (count <= 32) return [new("round16", 8, 1, 1), new("quarterfinal", 2, 2, 2), new("semifinal", 1, 2, 3), new("final", 1, 0, 3)];
        return [new("round16", 16, 1, 1), new("quarterfinal", 4, 1, 2), new("semifinal", 1, 2, 3), new("final", 1, 0, 3)];
    }

    private static TournamentRound Round(TournamentState state, string kind) => state.Plan.Rounds.Single(r => r.Kind == kind);
    private static bool IsQualifier(TournamentState state, TournamentGroup group) => Round(state, "qualifier").Id == group.RoundId;

    public static TournamentMapRequirement[] Requirements(TournamentState state)
    {
        var count = state.Plan.Submissions.Length;
        var requirements = new List<TournamentMapRequirement>();
        if (count > QualifierLimit)
        {
            var round = Round(state, "qualifier");
            requirements.Add(new("qualifier", 1, 0, state.Plan.Maps.Count(m => m.RoundId == round.Id && m.Kind == "qualifier" && m.Leg == 1), 0));
        }
        foreach (var shape in Shape(Math.Min(count, QualifierLimit)))
        {
            var round = Round(state, shape.Kind);
            int regular = state.Plan.Maps.Count(m => m.RoundId == round.Id && m.Kind == "regular" && m.Leg >= 1 && m.Leg <= shape.Legs);
            int tiebreak = state.Plan.Maps.Count(m => m.RoundId == round.Id && m.Kind == "tiebreak");
            requirements.Add(new(shape.Kind, shape.Legs, shape.Groups, regular, tiebreak));
        }
        return requirements.ToArray();
    }

    private static void RequireClosed(TournamentState state)
    {
        TournamentRecords.Require(state.Event?.ClosedAt is not null && state.Plan.Submissions.Length >= 8 &&
            state.Plan.Submissions.Length == state.Plan.Entries.Length &&
            state.Plan.Submissions.All(s => state.ConfirmedEntries.ContainsKey(s.EntryId)),
            "최소 8명의 출전본을 마감·확정한 후 대진을 편성하세요.");
    }

    private static void RequireMapSetup(TournamentState state)
    {
        TournamentRecords.Require(Requirements(state).All(r => r.Complete),
            "필요한 정규 차전 및 결정전 전용 맵을 모두 배정하세요.");
        TournamentRecords.Require(state.Plan.Bots.Length == 3, "대회 봇 3개의 고정 출전본이 필요합니다.");
        TournamentRecords.Validate(state.Plan);
    }

    public static bool CanScheduleQualification(TournamentState state, DateTimeOffset now) =>
        state.Event?.ClosedAt is not null && state.Plan.Submissions.Length > QualifierLimit &&
        now >= state.Plan.StartsAt && state.Bracket is null && state.Qualification is null &&
        Requirements(state).All(r => r.Complete);

    public static void ScheduleQualification(TournamentState state, DateTimeOffset now, int reservationWindow)
    {
        if (!CanScheduleQualification(state, now)) return;
        RequireClosed(state);
        var round = Round(state, "qualifier");
        if (!state.Plan.Groups.Any(g => g.RoundId == round.Id))
        {
            RequireMapSetup(state);
            var map = state.Plan.Maps.Single(m => m.RoundId == round.Id && m.Kind == "qualifier");
            var groups = new List<TournamentGroup>();
            var slots = new List<TournamentSlot>();
            var fixtures = new List<TournamentFixture>();
            var entrants = state.Plan.Submissions.OrderBy(s => s.SubmissionOrder).ToArray();
            for (int index = 0; index < entrants.Length; index++)
            {
                var group = new TournamentGroup(Id(state.Plan.Id, $"qualifier/{entrants[index].EntryId:D}"), round.Id, index + 1, 0);
                var groupSlots = new[]
                {
                    new TournamentSlot(Id(group.Id, "slot/0"), group.Id, 0, Characters[0], EntryId: entrants[index].EntryId),
                    new TournamentSlot(Id(group.Id, "slot/1"), group.Id, 1, "kobi", BotId: state.Plan.Bots[0].Id),
                    new TournamentSlot(Id(group.Id, "slot/2"), group.Id, 2, "kobi", BotId: state.Plan.Bots[1].Id),
                    new TournamentSlot(Id(group.Id, "slot/3"), group.Id, 3, "kobi", BotId: state.Plan.Bots[2].Id)
                };
                groups.Add(group);
                slots.AddRange(groupSlots);
                fixtures.Add(new(Id(group.Id, "fixture/1"), group.Id, map.Id, "qualifier", 1, groupSlots.Select(s => s.Id).ToArray()));
            }
            TournamentTransitions.Configure(state, state.Plan with { Groups = groups.ToArray(), Slots = slots.ToArray(), Fixtures = fixtures.ToArray() }, state.Revision);
            state.EventRevision++;
        }
        var qualifierGroups = state.Plan.Groups.Where(g => g.RoundId == round.Id).OrderBy(g => g.Order).ToArray();
        var qualifierFixtures = state.Plan.Fixtures.Where(f => f.Kind == "qualifier").ToDictionary(f => f.GroupId);
        var fixtureIds = qualifierFixtures.Values.Select(f => f.Id).ToHashSet();
        var attempts = state.Attempts.Where(a => a.Purpose == "official" && fixtureIds.Contains(a.FixtureId)).ToArray();
        int available = Math.Max(0, reservationWindow - attempts.Count(TournamentRecords.Pending));
        var alreadyReserved = attempts.Select(a => a.FixtureId).ToHashSet();
        foreach (var group in qualifierGroups)
        {
            if (available == 0) break;
            var fixture = qualifierFixtures[group.Id];
            if (alreadyReserved.Contains(fixture.Id)) continue;
            TournamentTransitions.Reserve(state, fixture.Id, Id(fixture.Id, "initial-request"), "official", now);
            available--;
        }
        RefreshQualification(state);
    }

    public static TournamentQualificationProgress QualificationProgress(TournamentState state,
        IReadOnlyDictionary<Guid, TournamentOfficialResult>? corrections = null)
    {
        int total = state.Plan.Submissions.Length;
        if (total <= QualifierLimit) return new(0, 0, 0, 0, 0, [], [], null);
        var fixtures = state.Plan.Fixtures.Where(f => f.Kind == "qualifier").ToDictionary(f => f.Id);
        var submissions = state.Plan.Submissions.ToDictionary(s => s.EntryId);
        var attempts = state.Attempts.Where(a => a.Purpose == "official" && fixtures.ContainsKey(a.FixtureId)).ToArray();
        var accepted = attempts.Where(a => a.State == "accepted" && a.Result is not null).ToArray();
        int active = attempts.Count(TournamentRecords.Pending);
        int review = attempts.Where(a => a.State == "needs-review").Select(a => a.FixtureId).Distinct().Count();
        var retryable = attempts.Where(a => a.State == "needs-review" && a.CleanupConfirmed)
            .Select(a => fixtures[a.FixtureId].GroupId).ToHashSet();
        var results = accepted.Select(a =>
        {
            var result = corrections?.GetValueOrDefault(a.ExecutionId) ?? a.Result!;
            var player = result.Players.Single(p => p.EntryId.HasValue);
            var entry = player.EntryId!.Value;
            return new QualifierResult(entry, player.Score, result.TimingVerified ? player.Timing?.TotalNs : null,
                submissions[entry].SubmissionOrder, new(a.ExecutionId, result.ResultVersion), player.InitializationFailure);
        }).ToArray();
        var missing = Array.Empty<Guid>();
        TournamentQualificationSelection? selection = null;
        if (results.Length == total && results.Select(r => r.EntryId).Distinct().Count() == total)
            (selection, missing) = Rank(results);
        return new(total, Math.Max(0, total - active - accepted.Length - review), active, accepted.Length, review, missing,
            state.Plan.Slots.Where(s => retryable.Contains(s.GroupId) && s.EntryId.HasValue).Select(s => s.EntryId!.Value).ToArray(), selection);
    }

    private static (TournamentQualificationSelection? Selection, Guid[] Missing) Rank(QualifierResult[] results)
    {
        var rows = new List<TournamentQualificationRank>();
        int position = 1;
        foreach (var scoreGroup in results.GroupBy(r => (r.Score, Failed: r.InitializationFailure is not null))
            .OrderByDescending(g => g.Key.Score).ThenBy(g => g.Key.Failed))
        {
            var tied = scoreGroup.OrderBy(r => r.EntryId).ToArray();
            int remaining = Math.Max(0, QualifierLimit - position + 1);
            if (remaining == 0 || remaining >= tied.Length)
            {
                rows.AddRange(tied.Select(r => new TournamentQualificationRank(r.EntryId, position, r.Score,
                    remaining > 0, null, null, r.Result, r.InitializationFailure)));
                position += tied.Length;
                continue;
            }
            if (scoreGroup.Key.Failed)
            {
                // No call was executed. Do not compare its zero measured time
                // against a valid participant's algorithm time.
                foreach (var (row, i) in tied.OrderBy(r => r.SubmissionOrder).Select((r, i) => (r, i)))
                    rows.Add(new(row.EntryId, position + Math.Min(i, remaining), row.Score, i < remaining,
                        null, row.SubmissionOrder, row.Result, row.InitializationFailure));
                position += tied.Length;
                continue;
            }
            var missing = tied.Where(r => r.TimingNs is null).Select(r => r.EntryId).ToArray();
            if (missing.Length > 0) return (null, missing);
            foreach (var timeGroup in tied.GroupBy(r => r.TimingNs!.Value).OrderBy(g => g.Key))
            {
                remaining = Math.Max(0, QualifierLimit - position + 1);
                var sameTime = timeGroup.OrderBy(r => r.SubmissionOrder).ToArray();
                bool useReceipt = remaining > 0 && remaining < sameTime.Length;
                for (int i = 0; i < sameTime.Length; i++)
                {
                    var row = sameTime[i];
                    var selected = i < remaining;
                    int rank = useReceipt ? position + Math.Min(i, remaining) : position;
                    rows.Add(new(row.EntryId, rank, row.Score, selected, row.TimingNs,
                        useReceipt ? row.SubmissionOrder : null, row.Result));
                }
                position += sameTime.Length;
            }
        }
        return (new(rows.ToArray()), []);
    }

    public static void RefreshQualification(TournamentState state)
    {
        if (state.Event is null || state.Plan.Submissions.Length <= QualifierLimit || state.Bracket is not null) return;
        state.Qualification = QualificationProgress(state).Selection;
    }

    public static TournamentAttempt RetryQualification(TournamentState state, Guid entryId, Guid requestId, DateTimeOffset now)
    {
        if (state.Attempts.SingleOrDefault(a => a.RequestId == requestId) is { } existing)
        {
            var group = state.Plan.Fixtures.Single(f => f.Id == existing.FixtureId).GroupId;
            TournamentRecords.Require(state.Plan.Slots.Any(s => s.GroupId == group && s.EntryId == entryId) &&
                state.Plan.Fixtures.Any(f => f.Id == existing.FixtureId && f.Kind == "qualifier"), "예선 재실행 요청 ID가 충돌합니다.");
            return existing;
        }
        TournamentRecords.Require(state.Bracket is null && state.Event?.ClosedAt is not null, "확정된 대진의 예선 기록을 변경할 수 없습니다.");
        var progress = QualificationProgress(state);
        if (progress.RetryableEntries.Contains(entryId))
        {
            var group = state.Plan.Slots.Single(s => s.EntryId == entryId &&
                state.Plan.Groups.Any(g => g.Id == s.GroupId && IsQualifier(state, g))).GroupId;
            var fixture = state.Plan.Fixtures.Single(f => f.GroupId == group && f.Kind == "qualifier");
            var failed = state.Attempts.Single(a => a.FixtureId == fixture.Id && a.State == "needs-review" && a.CleanupConfirmed);
            state.Attempts[state.Attempts.IndexOf(failed)] = failed with { State = "invalid", Reason = "administrator-retry" };
            return TournamentTransitions.Reserve(state, fixture.Id, requestId, "official", now, failed.RecoveryRetries + 1);
        }
        TournamentRecords.Require(progress.MissingTiming.Contains(entryId), "진출선의 시간 기록이 필요한 참가자만 재실행할 수 있습니다.");
        var attempt = state.Attempts.Single(a => a.State == "accepted" && a.Purpose == "official" &&
            a.Result?.Players.Any(p => p.EntryId == entryId) == true);
        var replay = TournamentTransitions.ReplayForTiming(state, attempt.ExecutionId, requestId, [entryId], now);
        state.Qualification = null;
        return replay;
    }

    public static bool ReadyForBracket(TournamentState state) => state.Event?.ClosedAt is not null &&
        state.Plan.Submissions.Length >= 8 && (state.Plan.Submissions.Length <= QualifierLimit || state.Qualification is not null);

    public static TournamentBracketLayout BuildBracket(TournamentState state, uint seed)
    {
        RequireClosed(state);
        TournamentRecords.Require(ReadyForBracket(state), "예선 선발 결과를 먼저 확정하세요.");
        TournamentRecords.Require(state.Plan.Bots.Length == 3, "대회 봇 3개의 고정 출전본이 필요합니다.");
        var entries = (state.Qualification is { } selection ? selection.Rankings.Where(r => r.Selected).Select(r => r.EntryId) :
            state.Plan.Submissions.Select(s => s.EntryId))
            .OrderBy(id => Id(state.Plan.Id, $"draw/{seed}/{id:D}")).ToArray();
        var shapes = Shape(entries.Length);
        var groups = new List<TournamentGroup>();
        var slots = new List<TournamentSlot>();
        var fixtures = new List<TournamentFixture>();
        var previous = Array.Empty<(Guid GroupId, int Rank)>();
        int entryIndex = 0;
        foreach (var shape in shapes)
        {
            var round = Round(state, shape.Kind);
            int realCount = previous.Length == 0 ? entries.Length : previous.Length;
            var next = new List<(Guid GroupId, int Rank)>();
            int sourceIndex = 0;
            for (int order = 1; order <= shape.Groups; order++)
            {
                var group = new TournamentGroup(Id(state.Plan.Id, $"{shape.Kind}/group/{order}"), round.Id, order, shape.Advance);
                groups.Add(group);
                int real = realCount / shape.Groups + (order <= realCount % shape.Groups ? 1 : 0);
                int size = shape.Kind == "final" ? 2 : 4;
                var groupSlots = new List<TournamentSlot>();
                for (int i = 0; i < size; i++)
                {
                    int corner = shape.Kind == "final" && i == 1 ? 3 : i;
                    var slot = new TournamentSlot(Id(group.Id, $"slot/{corner}"), group.Id, corner, Characters[i]);
                    if (i >= real) slot = slot with { BotId = state.Plan.Bots[i - real].Id, CharacterId = "kobi" };
                    else if (previous.Length == 0) slot = slot with { EntryId = entries[entryIndex++] };
                    else
                    {
                        var upstream = previous[sourceIndex++];
                        slot = slot with { FromGroupId = upstream.GroupId, FromRank = upstream.Rank };
                    }
                    groupSlots.Add(slot);
                }
                slots.AddRange(groupSlots);
                for (int leg = 1; leg <= shape.Legs; leg++)
                    if (state.Plan.Maps.SingleOrDefault(m => m.RoundId == round.Id && m.Kind == "regular" && m.Leg == leg) is { } map)
                        fixtures.Add(new(Id(group.Id, $"fixture/{leg}"), group.Id, map.Id, "regular", leg, groupSlots.Select(s => s.Id).ToArray()));
                for (int rank = 1; rank <= shape.Advance; rank++) next.Add((group.Id, rank));
            }
            // Interleave groups by rank to distribute advancing positions.
            previous = next.OrderBy(s => s.Rank).ToArray();
        }
        TournamentRecords.Require(entryIndex == entries.Length &&
            slots.Where(s => s.EntryId.HasValue).Select(s => s.EntryId!.Value).ToHashSet().SetEquals(entries) &&
            groups.All(g => g.AdvanceCount == slots.Count(s => s.FromGroupId == g.Id)) &&
            slots.Where(s => s.FromGroupId.HasValue).Select(s => (s.FromGroupId, s.FromRank)).Distinct().Count() ==
            slots.Count(s => s.FromGroupId.HasValue), "본선 진출 자리 연결이 올바르지 않습니다.");
        return new(groups.ToArray(), slots.ToArray(), fixtures.ToArray());
    }

    public static void ConfirmBracket(TournamentState state, long expectedRevision, uint seed, DateTimeOffset now)
    {
        if (state.Bracket is { } confirmed)
        {
            TournamentRecords.Require(confirmed.Seed == seed, "이미 본선 대진이 확정되었습니다.");
            return;
        }
        TournamentRecords.Require(state.Revision == expectedRevision, "대회 기록이 변경되었습니다. 대진을 다시 확인하세요.");
        RequireMapSetup(state);
        var bracket = BuildBracket(state, seed);
        TournamentRecords.Require(bracket.Groups.All(g =>
            bracket.Fixtures.Count(f => f.GroupId == g.Id) == Shape(state.Plan.Submissions.Length > QualifierLimit ? QualifierLimit : state.Plan.Submissions.Length)
                .Single(s => Round(state, s.Kind).Id == g.RoundId).Legs), "정규 차전 맵 배정을 확인하세요.");
        TournamentTransitions.Configure(state, state.Plan with
        {
            Groups = [.. state.Plan.Groups, .. bracket.Groups],
            Slots = [.. state.Plan.Slots, .. bracket.Slots],
            Fixtures = [.. state.Plan.Fixtures, .. bracket.Fixtures]
        }, expectedRevision);
        state.Bracket = new(seed, now);
        state.EventRevision++;
    }

    public static TournamentBracketLayout ConfirmedLayout(TournamentState state)
    {
        var groups = state.Plan.Groups.Where(g => !IsQualifier(state, g)).ToArray();
        var ids = groups.Select(g => g.Id).ToHashSet();
        var fixtures = state.Plan.Fixtures.Where(f => ids.Contains(f.GroupId) && f.Kind == "regular").ToArray();
        var regularSlots = fixtures.SelectMany(f => f.SlotIds).ToHashSet();
        return new(groups, state.Plan.Slots.Where(s => regularSlots.Contains(s.Id)).ToArray(), fixtures);
    }

    // A corrected qualifier result is allowed to invalidate an unplayed draw.
    // Once a main-round execution exists, preserve its immutable input evidence.
    public static bool ReopenForCorrection(TournamentState state, TournamentOfficialResult offered)
    {
        if (state.Bracket is null) return true;
        var proposed = QualificationProgress(state, new Dictionary<Guid, TournamentOfficialResult> { [offered.ExecutionId] = offered }).Selection;
        if (proposed is not null && state.Qualification is { } previous &&
            previous.Rankings.Where(r => r.Selected).Select(r => r.EntryId).ToHashSet()
                .SetEquals(proposed.Rankings.Where(r => r.Selected).Select(r => r.EntryId)))
        {
            state.Qualification = proposed;
            return true;
        }
        if (MainAttempts(state).Any())
        {
            state.QualificationReviewRequired = true;
            if (!state.QualificationConflicts.Any(c => c.ExecutionId == offered.ExecutionId && c.Offered.ResultVersion == offered.ResultVersion))
                state.QualificationConflicts.Add(new(offered.ExecutionId,
                    TournamentTransitions.Attempt(state, offered.ExecutionId).Result!.ResultVersion, offered));
            return false;
        }
        var groups = state.Plan.Groups.Where(g => IsQualifier(state, g)).ToArray();
        var ids = groups.Select(g => g.Id).ToHashSet();
        state.Plan = state.Plan with { Groups = groups, Slots = state.Plan.Slots.Where(s => ids.Contains(s.GroupId)).ToArray(),
            Fixtures = state.Plan.Fixtures.Where(f => ids.Contains(f.GroupId)).ToArray() };
        state.Bracket = null;
        state.Qualification = null;
        state.EventRevision++;
        return true;
    }

    private static IEnumerable<TournamentAttempt> MainAttempts(TournamentState state)
    {
        var mainFixtures = state.Plan.Fixtures.Where(f => f.Kind != "qualifier").Select(f => f.Id).ToHashSet();
        return state.Attempts.Where(a => a.Purpose == "official" && mainFixtures.Contains(a.FixtureId));
    }

    public static void ResolveReview(TournamentState state, Guid requestId, Guid administratorId, long expectedRevision,
        string action, string reason, DateTimeOffset now)
    {
        if (state.ReviewResolutions.SingleOrDefault(r => r.RequestId == requestId) is { } previous)
        {
            TournamentRecords.Require(previous.AdministratorId == administratorId && previous.Action == action && previous.Reason == reason,
                "판정 확인 요청 ID가 충돌합니다.");
            return;
        }
        TournamentRecords.Require(requestId != Guid.Empty && administratorId != Guid.Empty && state.Revision == expectedRevision &&
            TournamentMainRounds.RequiresReview(state) && !string.IsNullOrWhiteSpace(reason) && reason.Length <= 2000,
            "판정 확인 내용 또는 최신 대회 기록을 확인하세요.");
        var qualificationConflicts = state.QualificationConflicts.ToArray();
        var mainConflicts = state.MainResultConflicts.ToArray();
        var resolution = new TournamentReviewResolution(requestId, administratorId, action, reason, now,
            state.QualificationReviewRequired, qualificationConflicts, mainConflicts);
        if (action is "fence-main" or "rebuild-qualification")
        {
            TournamentRecords.Require(state.QualificationReviewRequired && qualificationConflicts.Length > 0 &&
                mainConflicts.Length == 0 && state.Bracket is not null, "재편성할 예선 정정 기록을 확인하세요.");
            var attempts = MainAttempts(state).ToArray();
            TournamentRecords.Require(attempts.All(a => a.Result is null) && state.Decisions.Count == 0,
                "완료된 본선 경기가 있어 자동 재편성할 수 없습니다.");
            if (action == "fence-main")
            {
                foreach (var attempt in attempts.Where(a => !a.CleanupConfirmed))
                {
                    state.Attempts[state.Attempts.IndexOf(attempt)] = attempt with
                    {
                        State = "cancelling", Reason = "qualification-correction", ReviewReason = "qualification-correction",
                        RetryAfter = null, ConnectionRetryPending = false
                    };
                    state.RecoveryEvents.Add(new(attempt.ExecutionId, "qualification-fence", reason, now, AdministratorId: administratorId));
                }
                state.ReviewResolutions.Add(resolution);
                return;
            }
            TournamentRecords.Require(attempts.All(a => a.CleanupConfirmed && a.FinalizationComplete),
                "기존 본선 실행의 종료와 정리를 먼저 완료하세요.");
            var corrections = qualificationConflicts.GroupBy(c => c.ExecutionId)
                .ToDictionary(g => g.Key, g => g.MaxBy(c => c.Offered.ResultVersion)!.Offered);
            var selection = QualificationProgress(state, corrections).Selection;
            TournamentRecords.Require(selection is not null, "정정된 기록으로 예선 진출자를 확정할 수 없습니다.");
            foreach (var correction in corrections.Values)
            {
                var attempt = TournamentTransitions.Attempt(state, correction.ExecutionId);
                state.Attempts[state.Attempts.IndexOf(attempt)] = attempt with
                {
                    EarlierResults = [.. attempt.EarlierResults ?? [], attempt.Result!], Result = correction,
                    Reason = correction.Players.Where(p => p.EntryId.HasValue).All(p => p.Timing?.TotalNs.HasValue == true)
                        ? null : "timing-incomplete"
                };
            }
            state.Qualification = selection;
            var seed = state.Bracket!.Seed;
            var groups = state.Plan.Groups.Where(g => IsQualifier(state, g)).ToArray();
            var groupIds = groups.Select(g => g.Id).ToHashSet();
            var bracket = BuildBracket(state, seed);
            TournamentRecords.Require(attempts.All(a => bracket.Fixtures.Any(f => f.Id == a.FixtureId)),
                "재편성 대진에서 기존 경기 기록의 식별자를 보존할 수 없습니다.");
            state.Plan = state.Plan with
            {
                Groups = [.. groups, .. bracket.Groups],
                Slots = [.. state.Plan.Slots.Where(s => groupIds.Contains(s.GroupId)), .. bracket.Slots],
                Fixtures = [.. state.Plan.Fixtures.Where(f => groupIds.Contains(f.GroupId)), .. bracket.Fixtures]
            };
            TournamentRecords.Validate(state.Plan);
            foreach (var attempt in attempts)
                state.Attempts[state.Attempts.IndexOf(attempt)] = attempt with
                { State = "invalid", Reason = "qualification-correction", ReviewReason = null, RetryAfter = null, ConnectionRetryPending = false };
            state.Bracket = new(seed, now);
            state.EventRevision++;
        }
        else TournamentRecords.Require(action == "retain-confirmed", "판정 확인 방식을 확인하세요.");
        state.QualificationReviewRequired = false;
        state.QualificationConflicts.Clear();
        state.MainResultConflicts.Clear();
        state.ReviewResolutions.Add(resolution);
    }
}
