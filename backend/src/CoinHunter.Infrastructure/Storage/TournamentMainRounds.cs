using System.Security.Cryptography;
using System.Text;

namespace CoinHunter.Infrastructure.Storage;

public sealed record TournamentMainFixtureProgress(Guid FixtureId, string Kind, int Leg, Guid? ExecutionId,
    string State, string? Reason, int Attempts, bool CanRetry, TournamentPlayerResult[]? Players);
public sealed record TournamentMainGroupProgress(Guid GroupId, string Round, int Order, int AdvanceCount,
    string State, int RegularCompleted, int RegularTotal, TournamentRank[] Rankings, Guid[] MissingTiming,
    TournamentMainFixtureProgress[] Fixtures, TournamentDecision? Decision);

public static class TournamentMainRounds
{
    private sealed record Score(Guid Entry, long Total);
    private sealed record Tie(Guid[] Entries, TournamentFixture? Fixture, TournamentAttempt? Accepted);
    private sealed record Evaluation(int ExpectedLegs, TournamentAttempt[] Regular, TournamentRank[] Totals,
        Tie[] Ties, Guid[] MissingTiming, TournamentRank[]? Rankings, string Basis, TournamentResultReference[] Results);

    private static Guid Id(Guid parent, string part) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{parent:D}/{part}"))[..16]);

    private static TournamentRound Round(TournamentState state, TournamentGroup group) =>
        state.Plan.Rounds.Single(r => r.Id == group.RoundId);

    internal static int ExpectedLegs(string kind) => kind switch
    {
        "round16" => 1, "quarterfinal" => 2, "semifinal" or "final" => 3, _ => 1
    };

    private static TournamentAttempt? Accepted(TournamentState state, Guid fixtureId) =>
        state.Attempts.SingleOrDefault(a => a.FixtureId == fixtureId && a.Purpose == "official" && a.State == "accepted");
    private static TournamentResultReference Reference(TournamentAttempt attempt) =>
        new(attempt.ExecutionId, attempt.Result!.ResultVersion);

    private static TournamentSlot[] Slots(TournamentState state, TournamentFixture fixture) =>
        fixture.SlotIds.Select(id => state.Plan.Slots.Single(s => s.Id == id)).ToArray();

    private static Guid[] Entries(TournamentState state, TournamentFixture fixture) =>
        Slots(state, fixture).Select(state.EntryFor).OfType<Guid>().ToArray();

    private static Tie FindTie(TournamentState state, Guid groupId, Guid[] entries)
    {
        var set = entries.ToHashSet();
        var matches = state.Plan.Fixtures.Where(f => f.GroupId == groupId && f.Kind == "tiebreak" &&
            set.SetEquals(Entries(state, f))).OrderBy(f => f.Leg).ToArray();
        var completed = matches.Select(f => (Fixture: f, Attempt: Accepted(state, f.Id)))
            .Where(pair => pair.Attempt?.Result is not null).ToArray();
        TournamentRecords.Require(completed.Length <= 1, "동일 동점자에게 채택된 결정전이 중복되었습니다.");
        return completed.Length == 1 ? new(entries, completed[0].Fixture, completed[0].Attempt) :
            new(entries, matches.FirstOrDefault(), null);
    }

    private static Evaluation Evaluate(TournamentState state, TournamentGroup group)
    {
        var round = Round(state, group);
        int expected = ExpectedLegs(round.Kind);
        var fixtures = state.Plan.Fixtures.Where(f => f.GroupId == group.Id && f.Kind == "regular").OrderBy(f => f.Leg).ToArray();
        var regular = fixtures.Select(f => Accepted(state, f.Id)).Where(a => a?.Result is not null).Cast<TournamentAttempt>().ToArray();
        var sums = regular.SelectMany(a => a.Result!.Players).Where(p => p.EntryId.HasValue)
            .GroupBy(p => p.EntryId!.Value).Select(g => new Score(g.Key, g.Sum(p => (long)p.Score))).ToArray();
        var totals = sums.OrderByDescending(s => s.Total).ThenBy(s => s.Entry)
            .Select(s => new TournamentRank(s.Entry, 1 + sums.Count(other => other.Total > s.Total), s.Total)).ToArray();
        var references = regular.Select(Reference).ToList();
        if (regular.Length != expected)
            return new(expected, regular, totals, [], [], null, "score", references.ToArray());

        // Every regular leg must contain the same real entrants. Bot scores
        // are kept in the execution records and never consume advancement slots.
        var entrants = Entries(state, fixtures[0]).ToHashSet();
        TournamentRecords.Require(entrants.Count == totals.Length && totals.Length > 0 &&
            regular.All(a => entrants.SetEquals(a.Result!.Players.Where(p => p.EntryId.HasValue).Select(p => p.EntryId!.Value))),
            "정규 차전마다 실참가자가 일치해야 합니다.");
        int advancing = round.Kind == "final" ? 1 : group.AdvanceCount;
        if (advancing == 0 || advancing > totals.Length)
            return new(expected, regular, totals, [], [], null, "score", references.ToArray());

        var ties = new List<Tie>();
        var missing = new List<Guid>();
        var rankings = new List<TournamentRank>();
        bool useTime = false, useOrder = false, useFailure = false;
        int position = 1;
        foreach (var regularScore in sums.GroupBy(s => s.Total).OrderByDescending(g => g.Key))
        {
            var entries = regularScore.Select(s => s.Entry).Order().ToArray();
            if (entries.Length == 1 || position > advancing)
            {
                rankings.AddRange(entries.Select(entry => new TournamentRank(entry, position, regularScore.Key)));
            }
            else
            {
                var tie = FindTie(state, group.Id, entries);
                ties.Add(tie);
                if (tie.Accepted is { } accepted)
                {
                    references.Add(Reference(accepted));
                    ResolveTie(state, accepted, entries, regularScore.Key, position, advancing, rankings, missing, ref useTime, ref useOrder, ref useFailure);
                }
            }
            position += entries.Length;
        }
        bool finished = ties.All(t => t.Accepted is not null) && missing.Count == 0 && rankings.Count == totals.Length;
        return new(expected, regular, totals, ties.ToArray(), missing.ToArray(), finished ? rankings.ToArray() : null,
            useOrder ? "submission-order" : useTime ? "tiebreak-time" : useFailure ? "initialization-failure" :
                ties.Count > 0 ? "tiebreak-score" : "score", references.ToArray());
    }

    private static void ResolveTie(TournamentState state, TournamentAttempt accepted, Guid[] entries, long regularScore,
        int position, int advancing, List<TournamentRank> rankings, List<Guid> missing, ref bool useTime, ref bool useOrder, ref bool useFailure)
    {
        var result = accepted.Result!;
        var players = result.Players.Where(p => p.EntryId.HasValue).ToArray();
        TournamentRecords.Require(players.Length == entries.Length && entries.ToHashSet().SetEquals(players.Select(p => p.EntryId!.Value)),
            "결정전 결과의 동점 참가자 구성이 일치하지 않습니다.");
        var reference = Reference(accepted);
        useFailure |= players.GroupBy(p => p.Score).Any(g => g.Any(p => p.InitializationFailure is null) &&
            g.Any(p => p.InitializationFailure is not null));
        foreach (var scoreGroup in players.GroupBy(p => (p.Score, Failed: p.InitializationFailure is not null))
            .OrderByDescending(g => g.Key.Score).ThenBy(g => g.Key.Failed))
        {
            var tied = scoreGroup.OrderBy(p => p.EntryId).ToArray();
            if (tied.Length == 1 || position > advancing)
            {
                rankings.AddRange(tied.Select(p => new TournamentRank(p.EntryId!.Value, position, regularScore, p.Score, TiebreakResult: reference)));
                position += tied.Length;
                continue;
            }
            if (scoreGroup.Key.Failed)
            {
                useOrder = true;
                foreach (var (player, i) in tied.OrderBy(p => state.Plan.Submissions.Single(s => s.EntryId == p.EntryId).SubmissionOrder)
                    .Select((p, i) => (p, i)))
                    rankings.Add(new(player.EntryId!.Value, position + Math.Min(i, advancing - position + 1), regularScore,
                        player.Score, null, state.Plan.Submissions.Single(s => s.EntryId == player.EntryId).SubmissionOrder, reference));
                position += tied.Length;
                continue;
            }
            useTime = true;
            var unmeasured = tied.Where(p => !result.TimingVerified || p.Timing?.TotalNs is null).Select(p => p.EntryId!.Value).ToArray();
            if (unmeasured.Length > 0)
            {
                missing.AddRange(unmeasured);
                position += tied.Length;
                continue;
            }
            foreach (var timingGroup in tied.GroupBy(p => p.Timing!.TotalNs!.Value).OrderBy(g => g.Key))
            {
                var sameTime = timingGroup.OrderBy(p => state.Plan.Submissions.Single(s => s.EntryId == p.EntryId).SubmissionOrder).ToArray();
                bool useReceipt = sameTime.Length > 1 && position <= advancing;
                useOrder |= useReceipt;
                for (int i = 0; i < sameTime.Length; i++)
                {
                    var player = sameTime[i];
                    int rank = useReceipt ? position + Math.Min(i, advancing - position + 1) : position;
                    rankings.Add(new(player.EntryId!.Value, rank, regularScore, player.Score, timingGroup.Key,
                        useReceipt ? state.Plan.Submissions.Single(s => s.EntryId == player.EntryId).SubmissionOrder : null, reference));
                }
                position += sameTime.Length;
            }
        }
    }

    internal static void TryDecide(TournamentState state, Guid groupId, DateTimeOffset now)
    {
        if (state.Decisions.Any(d => d.GroupId == groupId) || RequiresReview(state)) return;
        var group = state.Plan.Groups.Single(g => g.Id == groupId);
        var round = Round(state, group);
        if (round.Kind == "qualifier") return;
        var evaluation = Evaluate(state, group);
        if (evaluation.Rankings is not { } rankings) return;
        var destinations = state.Plan.Slots.Where(s => s.FromGroupId == groupId).ToArray();
        if (round.Kind != "final" && destinations.Length != group.AdvanceCount) return;
        foreach (var slot in destinations)
        {
            var entrant = rankings.Single(r => r.Rank == slot.FromRank).EntryId;
            TournamentRecords.Require(!state.AssignedEntries.TryGetValue(slot.Id, out var assigned) || assigned == entrant,
                "다음 조의 진출 자리와 공식 결과가 충돌합니다.");
            state.AssignedEntries[slot.Id] = entrant;
        }
        state.Decisions.Add(new(groupId, evaluation.Basis, rankings, evaluation.Results, now));
        if (round.Kind == "final" && state.Event is not null) state.MainCompletedAt = now;
    }

    public static bool RequiresReview(TournamentState state) =>
        state.QualificationReviewRequired || state.MainResultConflicts.Count > 0;

    public static bool CanSchedule(TournamentState state, DateTimeOffset now) =>
        state.Event?.ClosedAt is not null && state.Bracket is not null && state.MainCompletedAt is null &&
        !RequiresReview(state) && now >= state.Plan.StartsAt;

    private static TournamentFixture AllocateTie(TournamentState state, TournamentGroup group, Guid[] entries)
    {
        var used = state.Plan.Fixtures.Where(f => f.Kind == "tiebreak").Select(f => f.MapId).ToHashSet();
        var map = state.Plan.Maps.Where(m => m.RoundId == group.RoundId && m.Kind == "tiebreak" && !used.Contains(m.Id))
            .OrderBy(m => m.Leg).FirstOrDefault() ?? throw new ServiceFault(409, "배정할 수 있는 결정전 전용 맵이 없습니다.");
        var fixtureId = Id(group.Id, $"tiebreak/{map.Id:D}");
        var regular = state.Plan.Fixtures.Single(f => f.GroupId == group.Id && f.Kind == "regular" && f.Leg == 1);
        var selected = Slots(state, regular).Where(s => state.EntryFor(s) is { } entry && entries.Contains(entry)).ToList();
        TournamentRecords.Require(selected.Count == entries.Length, "결정전 출전 자리를 확인하세요.");
        var extra = new List<TournamentSlot>();
        if (Round(state, group).Kind != "final")
        {
            var occupied = selected.Select(s => s.StartSlot).ToHashSet();
            foreach (int corner in Enumerable.Range(0, 4).Where(corner => !occupied.Contains(corner)))
                extra.Add(new(Id(fixtureId, $"bot/{corner}"), group.Id, corner, "kobi", BotId: state.Plan.Bots[extra.Count].Id));
        }
        var fixture = new TournamentFixture(fixtureId, group.Id, map.Id, "tiebreak", map.Leg,
            selected.Concat(extra).OrderBy(s => s.StartSlot).Select(s => s.Id).ToArray());
        TournamentTransitions.Configure(state, state.Plan with
        {
            Slots = [.. state.Plan.Slots, .. extra],
            Fixtures = [.. state.Plan.Fixtures, fixture]
        }, state.Revision);
        return fixture;
    }

    public static void Schedule(TournamentState state, DateTimeOffset now, int reservationWindow)
    {
        if (!CanSchedule(state, now)) return;
        var groups = state.Plan.Groups.Where(g => Round(state, g).Kind != "qualifier").ToArray();
        var undecided = groups.Where(g => !state.Decisions.Any(d => d.GroupId == g.Id)).ToArray();
        if (undecided.Length == 0) return;
        var currentOrder = undecided.Min(g => Round(state, g).Order);
        int available = Math.Max(0, reservationWindow - state.Attempts.Count(a => a.Purpose == "official" && TournamentRecords.Pending(a)));

        // Complete each round before opening the next one. Within the round,
        // independent groups can progress as soon as their own prior leg is accepted.
        foreach (var group in undecided.Where(g => Round(state, g).Order == currentOrder).OrderBy(g => g.Order))
        {
            var regular = state.Plan.Fixtures.Where(f => f.GroupId == group.Id && f.Kind == "regular").OrderBy(f => f.Leg).ToArray();
            if (regular.Length == 0 || Slots(state, regular[0]).Any(s => !state.EntryFor(s).HasValue && !s.BotId.HasValue)) continue;
            var nextLeg = regular.FirstOrDefault(f => Accepted(state, f.Id) is null);
            if (nextLeg is not null)
            {
                var previous = state.Attempts.Where(a => a.FixtureId == nextLeg.Id && a.Purpose == "official")
                    .MaxBy(a => a.Number);
                if (available > 0 && (previous is null || previous is { State: "invalid", CleanupConfirmed: true, Reason: "qualification-correction" }))
                {
                    var requestId = Id(nextLeg.Id, previous is null ? "initial-request" : $"qualification-correction/{previous.Number + 1}");
                    var replacement = TournamentTransitions.Reserve(state, nextLeg.Id, requestId, "official", now, previous?.RecoveryRetries ?? 0);
                    if (previous is not null) TournamentTransitions.RecordReplacement(state, previous, replacement, now, null);
                    available--;
                }
                continue;
            }
            TryDecide(state, group.Id, now);
            if (state.Decisions.Any(d => d.GroupId == group.Id)) continue;
            var evaluation = Evaluate(state, group);
            foreach (var tie in evaluation.Ties.Where(t => t.Accepted is null))
            {
                var fixture = tie.Fixture ?? AllocateTie(state, group, tie.Entries);
                if (available == 0 || state.Attempts.Any(a => a.FixtureId == fixture.Id && a.Purpose == "official")) continue;
                TournamentTransitions.Reserve(state, fixture.Id, Id(fixture.Id, "initial-request"), "official", now);
                available--;
            }
        }
    }

    public static TournamentMainGroupProgress[] Progress(TournamentState state, DateTimeOffset now)
    {
        if (state.Bracket is null) return [];
        return state.Plan.Groups.Where(g => Round(state, g).Kind != "qualifier")
            .OrderBy(g => Round(state, g).Order).ThenBy(g => g.Order)
            .Select(group =>
            {
                var evaluation = Evaluate(state, group);
                var decision = state.Decisions.SingleOrDefault(d => d.GroupId == group.Id);
                var fixtures = state.Plan.Fixtures.Where(f => f.GroupId == group.Id).OrderBy(f => f.Kind == "regular" ? 0 : 1).ThenBy(f => f.Leg)
                    .Select(fixture =>
                    {
                        var attempts = state.Attempts.Where(a => a.Purpose == "official" && a.FixtureId == fixture.Id).OrderByDescending(a => a.Number).ToArray();
                        var latest = attempts.FirstOrDefault();
                        bool missingTiming = fixture.Kind == "tiebreak" && latest?.State == "accepted" &&
                            latest.Result?.Players.Any(p => p.EntryId is { } entry && evaluation.MissingTiming.Contains(entry)) == true;
                        bool retryable = decision is null && !RequiresReview(state) &&
                            (latest is { State: "needs-review", CleanupConfirmed: true } || missingTiming);
                        return new TournamentMainFixtureProgress(fixture.Id, fixture.Kind, fixture.Leg, latest?.ExecutionId,
                            missingTiming ? "timing-missing" : latest?.State ?? "waiting", latest?.Reason, attempts.Length, retryable,
                            latest?.State == "accepted" ? latest.Result?.Players : null);
                    }).ToArray();
                string status = decision is not null ? "confirmed" : RequiresReview(state) || fixtures.Any(f => f.State == "needs-review") ? "needs-review" :
                    evaluation.MissingTiming.Length > 0 ? "timing-missing" : evaluation.Regular.Length == evaluation.ExpectedLegs ? "tiebreak" :
                    now < state.Plan.StartsAt ? "waiting-start" : fixtures.Any(f => f.State is "reserved" or "prepared" or "running" or "awaiting-records" or "cancelling" or "accepted") ? "regular" : "waiting";
                return new TournamentMainGroupProgress(group.Id, Round(state, group).Kind, group.Order, group.AdvanceCount, status,
                    evaluation.Regular.Length, evaluation.ExpectedLegs, decision?.Rankings ?? evaluation.Totals,
                    evaluation.MissingTiming, fixtures, decision);
            }).ToArray();
    }

    public static TournamentAttempt Retry(TournamentState state, Guid executionId, Guid requestId, DateTimeOffset now)
    {
        var attempt = TournamentTransitions.Attempt(state, executionId);
        var fixture = state.Plan.Fixtures.Single(f => f.Id == attempt.FixtureId);
        TournamentRecords.Require(attempt.Purpose == "official" && fixture.Kind is "regular" or "tiebreak" && state.Bracket is not null,
            "본선 공식 경기만 재실행할 수 있습니다.");
        if (state.Attempts.SingleOrDefault(a => a.RequestId == requestId) is { } existing)
        {
            TournamentRecords.Require(existing.FixtureId == fixture.Id && existing.Purpose == "official", "본선 재실행 요청 ID가 충돌합니다.");
            return existing;
        }
        TournamentRecords.Require(!RequiresReview(state) && !state.Decisions.Any(d => d.GroupId == fixture.GroupId),
            "확정되었거나 판정 확인이 필요한 조의 결과를 변경할 수 없습니다.");
        if (attempt.State == "needs-review" && attempt.CleanupConfirmed)
        {
            state.Attempts[state.Attempts.IndexOf(attempt)] = attempt with { State = "invalid", Reason = "administrator-retry" };
            return TournamentTransitions.Reserve(state, fixture.Id, requestId, "official", now, attempt.RecoveryRetries + 1);
        }
        var evaluation = Evaluate(state, state.Plan.Groups.Single(g => g.Id == fixture.GroupId));
        var missing = attempt.Result?.Players.Where(p => p.EntryId is { } entry && evaluation.MissingTiming.Contains(entry))
            .Select(p => p.EntryId!.Value).ToArray() ?? [];
        TournamentRecords.Require(fixture.Kind == "tiebreak" && missing.Length > 0, "판정에 필요한 시간 기록이 누락된 결정전만 재실행할 수 있습니다.");
        return TournamentTransitions.ReplayForTiming(state, executionId, requestId, missing, now);
    }
}
