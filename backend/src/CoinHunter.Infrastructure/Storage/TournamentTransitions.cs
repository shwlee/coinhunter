using System.Text.Json;
using CoinHunter.Contracts;

namespace CoinHunter.Infrastructure.Storage;

// Domain mutations are called within ITournamentStore.ChangeAsync. They never
// perform network or file I/O and are safe to execute after an uncertain commit.
public static class TournamentTransitions
{
    public static long Configure(TournamentState state, TournamentPlan plan, long expectedRevision)
    {
        TournamentRecords.Validate(plan);
        TournamentRecords.Require(plan.Id == state.Plan.Id && plan.AdministratorId == state.Plan.AdministratorId,
            "대회 소유 식별자를 변경할 수 없습니다.");
        if (Same(state.Plan, plan)) return state.Revision;
        TournamentRecords.Require(state.Revision == expectedRevision, "대회 설정이 변경되었습니다. 다시 조회하세요.");
        // Preserve every input already used by a physical execution. During
        // qualification the bracket can be extended by adding new rounds,
        // groups and fixtures without rewriting any completed games.
        if (state.Attempts.Any(a => a.Purpose == "official"))
        {
            var previous = state.Plan;
            TournamentRecords.Require(previous.SubmissionDeadline == plan.SubmissionDeadline && previous.StartsAt == plan.StartsAt,
                "실행이 시작된 대회의 일정을 변경할 수 없습니다.");
            Preserve(previous.Entries, plan.Entries, e => e.Id);
            Preserve(previous.Submissions, plan.Submissions, s => s.Id);
            Preserve(previous.Bots, plan.Bots, b => b.Id);
            Preserve(previous.Rounds, plan.Rounds, r => r.Id);
            Preserve(previous.Groups, plan.Groups, g => g.Id);
            Preserve(previous.Slots, plan.Slots, s => s.Id);
            Preserve(previous.Maps, plan.Maps, m => m.Id);
            Preserve(previous.Fixtures, plan.Fixtures, f => f.Id);
            TournamentRecords.Require(plan.Entries.Length == previous.Entries.Length && plan.Submissions.Length == previous.Submissions.Length,
                "공식 실행이 시작된 대회의 출전본을 추가하거나 변경할 수 없습니다.");
        }
        // v7 trials referenced the current plan. Materialize their original
        // inputs before allowing a draft edit, including trials still running.
        foreach (var attempt in state.Attempts.Where(a => a.Purpose == "test" && a.TestInputs is null).ToArray())
            Replace(state, attempt with { TestInputs = new(state.Execution(attempt), state.FrozenSources(attempt)) });
        state.Plan = plan;
        return state.Revision + 1;
    }

    private static bool Same<T>(T left, T right) => JsonElement.DeepEquals(
        JsonSerializer.SerializeToElement(left, Protocol.JsonOptions), JsonSerializer.SerializeToElement(right, Protocol.JsonOptions));

    private static void Preserve<T>(T[] previous, T[] current, Func<T, Guid> id)
    {
        var byId = current.ToDictionary(id);
        TournamentRecords.Require(previous.All(item => byId.TryGetValue(id(item), out var found) && Same(item, found)),
            "이미 확정된 대회 실행의 입력을 변경할 수 없습니다.");
    }

    public static TournamentAttempt Reserve(TournamentState state, Guid fixtureId, Guid requestId, string purpose,
        DateTimeOffset now, int recoveryRetries = 0)
    {
        TournamentRecords.Require(requestId != Guid.Empty && purpose is "official" or "test", "경기 예약 요청을 확인하세요.");
        if (state.Attempts.SingleOrDefault(a => a.RequestId == requestId) is { } previous)
        {
            TournamentRecords.Require(previous.FixtureId == fixtureId && previous.Purpose == purpose, "경기 예약 ID가 충돌합니다.");
            return previous;
        }
        var fixture = state.Plan.Fixtures.SingleOrDefault(f => f.Id == fixtureId)
            ?? throw new ServiceFault(404, "대회 차전을 찾을 수 없습니다.");
        if (purpose == "official")
        {
            if (state.Event is not null) TournamentRecords.Require(state.Event.ClosedAt.HasValue &&
                state.Plan.Submissions.All(s => state.ConfirmedEntries.ContainsKey(s.EntryId)), "참가 접수를 먼저 확정하세요.");
            TournamentRecords.Require(now >= state.Plan.StartsAt && state.Plan.Entries.Length >= 8 &&
                state.Plan.Submissions.Length >= 8, "공식 경기 시작 조건을 확인하세요.");
            TournamentRecords.Require(!state.Decisions.Any(d => d.GroupId == fixture.GroupId) &&
                !state.Attempts.Any(a => a.FixtureId == fixtureId && a.Purpose == "official" &&
                    (TournamentRecords.Pending(a) || a.State is "accepted" or "needs-review" || !a.CleanupConfirmed)),
                "기존 공식 실행이 종료되거나 판정되지 않았습니다.");
        }
        var group = state.Plan.Groups.Single(g => g.Id == fixture.GroupId);
        var round = state.Plan.Rounds.Single(r => r.Id == group.RoundId);
        var slots = fixture.SlotIds.Select(id => state.Plan.Slots.Single(s => s.Id == id)).OrderBy(s => s.StartSlot).ToArray();
        int realPlayers = slots.Count(s => state.EntryFor(s).HasValue);
        TournamentRecords.Require(slots.All(s => state.EntryFor(s).HasValue || s.BotId.HasValue) &&
            slots.Select(s => state.EntryFor(s)).Where(e => e.HasValue).Distinct().Count() == realPlayers && realPlayers > 0,
            "경기에 참가할 출전 자리가 확정되지 않았습니다.");
        if (purpose == "official")
        {
            if (state.Event is not null && round.Kind != "qualifier")
            {
                TournamentRecords.Require(state.Bracket is not null && !TournamentMainRounds.RequiresReview(state),
                    "본선 대진과 예선 선발 결과를 먼저 확정하세요.");
                var previousRounds = state.Plan.Rounds.Where(r => r.Kind != "qualifier" && r.Order < round.Order).Select(r => r.Id).ToHashSet();
                TournamentRecords.Require(state.Plan.Groups.Where(g => previousRounds.Contains(g.RoundId))
                    .All(g => state.Decisions.Any(d => d.GroupId == g.Id)), "앞선 라운드의 모든 조 결과를 먼저 확정하세요.");
            }
            TournamentRecords.Require(round.Kind == "final" ? slots.Length == 2 && realPlayers == 2 : slots.Length == 4 &&
                (round.Kind != "qualifier" || realPlayers == 1), "라운드별 참가자 및 봇 구성을 확인하세요.");
            TournamentRecords.Require(round.Kind == "qualifier"
                ? fixture.Kind == "qualifier" && fixture.Leg == 1 && state.Plan.Submissions.Length > 64
                : fixture.Kind is "regular" or "tiebreak", "예선 개최 또는 차전 종류가 규칙에 맞지 않습니다.");
            if (fixture.Kind == "regular")
            {
                int expectedLegs = TournamentMainRounds.ExpectedLegs(round.Kind);
                TournamentRecords.Require(fixture.Leg <= expectedLegs &&
                    Enumerable.Range(1, fixture.Leg - 1).All(leg => Accepted(state, group.Id, "regular", leg) is not null),
                    "앞선 차전의 공식 결과가 확정되어야 합니다.");
            }
            if (fixture.Kind == "tiebreak")
                RequireTiebreak(state, group, round, slots);
        }
        var participants = slots.Select((slot, index) =>
        {
            var entry = state.EntryFor(slot);
            var submission = entry.HasValue ? state.Plan.Submissions.SingleOrDefault(s => s.EntryId == entry) : null;
            var bot = slot.BotId.HasValue ? state.Plan.Bots.Single(b => b.Id == slot.BotId) : null;
            if (entry.HasValue && submission is null) throw new ServiceFault(409, "확정된 출전 코드가 없습니다.");
            var source = submission?.Source ?? bot!.Source;
            return new ParticipantRequest
            {
                PlayerId = index, RunId = Guid.NewGuid(), Language = submission?.Language ?? bot!.Language,
                Source = source with { SourceKey = Guid.NewGuid() }, StartSlot = slot.StartSlot, CharacterId = slot.CharacterId,
                Tournament = new(slot.Id, submission?.Id, bot?.Id)
            };
        }).ToArray();
        int number = state.Attempts.Where(a => a.FixtureId == fixtureId).Select(a => a.Number).DefaultIfEmpty().Max() + 1;
        var attempt = new TournamentAttempt(Guid.NewGuid(), requestId, fixtureId, number, purpose, participants, "reserved", now,
            RecoveryRetries: recoveryRetries);
        ContractValidation.Execution(state.Execution(attempt), allowCSharpCandidate: true);
        if (purpose == "test") attempt = attempt with { TestInputs = new(state.Execution(attempt), state.FrozenSources(attempt)) };
        state.Attempts.Add(attempt);
        return attempt;
    }

    public static TournamentAttempt Attempt(TournamentState state, Guid executionId) =>
        state.Attempts.SingleOrDefault(a => a.ExecutionId == executionId) ?? throw new ServiceFault(404, "대회 실행을 찾을 수 없습니다.");

    private static void Replace(TournamentState state, TournamentAttempt attempt) =>
        state.Attempts[state.Attempts.FindIndex(a => a.ExecutionId == attempt.ExecutionId)] = attempt;

    public static void Observe(TournamentState state, Guid executionId, string status, DateTimeOffset? retryAfter = null,
        string? reason = null, bool connectionFailure = false)
    {
        var attempt = Attempt(state, executionId);
        if (!TournamentRecords.Pending(attempt)) return;
        TournamentRecords.Require(status is "reserved" or "prepared" or "running" or "awaiting-records" or "cancelling", "실행 상태를 확인하세요.");
        // A stale network response may delay the next poll but cannot reverse a
        // running or fenced attempt back to admission.
        var order = new[] { "reserved", "prepared", "running", "awaiting-records", "cancelling" };
        if (Array.IndexOf(order, status) < Array.IndexOf(order, attempt.State)) status = attempt.State;
        if (connectionFailure && (!attempt.ConnectionRetryPending || reason != attempt.Reason))
            state.RecoveryEvents.Add(new(executionId, "connection-retry", reason, DateTimeOffset.UtcNow));
        else if (!connectionFailure && attempt.ConnectionRetryPending)
            state.RecoveryEvents.Add(new(executionId, "reconnected", attempt.Reason, DateTimeOffset.UtcNow));
        if (status == "cancelling" && attempt.State != status)
            state.RecoveryEvents.Add(new(executionId, "fencing", reason, DateTimeOffset.UtcNow));
        Replace(state, attempt with { State = status, RetryAfter = retryAfter, Reason = reason, ConnectionRetryPending = connectionFailure });
    }

    public static void RequestReview(TournamentState state, Guid executionId, string reason, bool fenceRequired)
    {
        var attempt = Attempt(state, executionId);
        if (!TournamentRecords.Pending(attempt)) return;
        if (attempt.ReviewReason != reason || attempt.State != (fenceRequired ? "cancelling" : "needs-review"))
            state.RecoveryEvents.Add(new(executionId, "review", reason, DateTimeOffset.UtcNow));
        Replace(state, attempt with { State = fenceRequired ? "cancelling" : "needs-review", ReviewReason = reason, Reason = reason,
            RetryAfter = null });
    }

    public static void CancelTest(TournamentState state, Guid executionId, Guid administratorId, DateTimeOffset now)
    {
        var attempt = state.Attempts.SingleOrDefault(a => a.ExecutionId == executionId && a.Purpose == "test")
            ?? throw new ServiceFault(404, "시험 경기를 찾을 수 없습니다.");
        if (attempt.CleanupConfirmed || attempt.State == "cancelling") return;
        TournamentRecords.Require(TournamentRecords.Pending(attempt) || attempt.State == "needs-review",
            "종료된 시험 경기는 취소할 수 없습니다.");
        Replace(state, attempt with { State = "cancelling", Reason = "test-cancelled", ReviewReason = null,
            RetryAfter = null, ConnectionRetryPending = false });
        state.RecoveryEvents.Add(new(executionId, "test-cancelled", null, now, AdministratorId: administratorId));
    }

    public static void Finalized(TournamentState state, Guid executionId)
    {
        var attempt = Attempt(state, executionId);
        if (TournamentRecords.PendingFinalization(attempt))
        {
            if (attempt.RetryAfter.HasValue) state.RecoveryEvents.Add(new(executionId, "finalization-recovered", null, DateTimeOffset.UtcNow));
            Replace(state, attempt with { FinalizationComplete = true, RetryAfter = null });
        }
    }

    public static void RetryFinalization(TournamentState state, Guid executionId, DateTimeOffset retryAfter, string? reason = null)
    {
        var attempt = Attempt(state, executionId);
        if (TournamentRecords.PendingFinalization(attempt))
        {
            if (!attempt.RetryAfter.HasValue) state.RecoveryEvents.Add(new(executionId, "finalization-retry", reason, DateTimeOffset.UtcNow));
            Replace(state, attempt with { RetryAfter = retryAfter });
        }
    }

    public static void RequireRecordIdentity(TournamentState state, TournamentAttempt attempt, GameRecordHeader record)
    {
        var expected = state.Execution(attempt);
        if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expected, Protocol.JsonOptions),
                JsonSerializer.SerializeToElement(record.Registration.Request, Protocol.JsonOptions)))
            throw new ServiceFault(409, "게임 DB의 실행 요청과 확정된 차전이 일치하지 않습니다.", "tournament_execution_mismatch");
    }

    public static string Adopt(TournamentState state, Guid executionId, GameRecordHeader record, GameResultNotification? notice, DateTimeOffset now,
        GameStoredResult? noticeResult = null)
    {
        var attempt = Attempt(state, executionId);
        RequireRecordIdentity(state, attempt, record);
        var stored = record.Result ?? throw new ServiceFault(409, "게임 DB의 결과 기록을 기다리고 있습니다.");
        if (notice is not null)
        {
            var notified = noticeResult ?? stored;
            TournamentRecords.Require(notice.ExecutionId == executionId && notice.ResultVersion == notified.Result.ResultVersion &&
                notice.NotificationId == notified.NotificationId && notified.Verification == "verified" &&
                notified.Result.MatchId == executionId && stored.Result.ResultVersion >= notified.Result.ResultVersion, "공식 결과 통지 식별자가 일치하지 않습니다.");
            if (state.Notices.SingleOrDefault(n => n.Id == notice.NotificationId) is { } previous)
            {
                TournamentRecords.Require(previous.ExecutionId == executionId && previous.ResultVersion == notice.ResultVersion, "결과 통지 ID가 충돌합니다.");
                return previous.Disposition;
            }
            TournamentRecords.Require(!state.Notices.Any(n => n.ExecutionId == executionId && n.ResultVersion == notice.ResultVersion),
                "동일 결과 버전에 다른 통지 ID가 존재합니다.");
        }
        string Disposition(string value)
        {
            if (notice is not null) state.Notices.Add(new(notice.NotificationId, executionId, notice.ResultVersion, value, now));
            return value;
        }
        if (notice is not null && stored.Result.ResultVersion > notice.ResultVersion)
            return Disposition("ignored");
        if (attempt.Purpose != "official")
        {
            if (TournamentRecords.Pending(attempt) || attempt.State == "needs-review" && !attempt.CleanupConfirmed)
                Replace(state, attempt with { State = "test-finished", CleanupConfirmed = true, RetryAfter = null, Reason = null });
            return Disposition("test");
        }
        if (attempt.State == "invalid" || attempt.State == "needs-review" && attempt.CleanupConfirmed)
            return Disposition("ignored");
        bool completeScoreRecord = record.Ingestion?.Status is "complete" or "recording-unverified";
        bool verified = stored.Verification == "verified" &&
            (completeScoreRecord || record.Ingestion?.ErrorCode == "request-recovery-failed");
        bool scoreVerified = record.Ingestion?.ScoreVerified == true && completeScoreRecord;
        // A damaged host request file may quarantine the host entry after the
        // game DB already sealed and verified the entire completed game.
        TournamentRecords.Require(stored.Result.Outcome == "finished" && (verified || scoreVerified),
            "게임 DB에서 점수가 검증되지 않았습니다.");
        ContractValidation.FinalResult(stored.Result with { ResultVersion = 1 }, state.Execution(attempt), privateTiming: true);
        var fixture = state.Plan.Fixtures.Single(f => f.Id == attempt.FixtureId);
        if (fixture.Kind == "tiebreak" && attempt.Result is null && OverlappingTiebreaks(state, fixture.GroupId,
            attempt.Participants.Where(p => p.Tournament?.SubmissionId.HasValue == true).Select(p => p.Tournament!.SubmissionId!.Value).ToHashSet())
            .Any(other => other.ExecutionId != executionId && other.State == "accepted"))
        {
            Replace(state, attempt with { State = "invalid", CleanupConfirmed = true, Reason = "duplicate-tiebreak", RetryAfter = null });
            return Disposition("ignored");
        }
        var players = attempt.Participants.Select(player =>
        {
            var binding = player.Tournament!;
            var entryId = binding.SubmissionId is { } submission ? state.Plan.Submissions.Single(s => s.Id == submission).EntryId : (Guid?)null;
            // Timing from a score-only receipt is evidence for diagnostics, not a
            // certified timing total a tie-break may depend on.
            var timing = stored.Verification == "verified" ?
                stored.Result.OfficialTiming?.SingleOrDefault(t => t.PlayerId == player.PlayerId) : null;
            var failure = record.Participants.SingleOrDefault(p => p.Participant.PlayerId == player.PlayerId)?.InitializationFailure;
            var score = stored.Result.Scores.Single(s => s.PlayerId == player.PlayerId).Score;
            TournamentRecords.Require(failure is null || entryId.HasValue && ContractValidation.InitializationFailure(failure) &&
                score == 0 && (timing is null || timing.Invoked == 0 && timing.Unknown == 0),
                "초기화 실패 참가자의 점수 또는 호출 기록이 올바르지 않습니다.");
            return new TournamentPlayerResult(player.PlayerId, binding.SlotId, entryId, binding.BotId,
                score, timing, failure);
        }).ToArray();
        bool timingVerified = stored.Verification == "verified";
        bool completeTiming = timingVerified && players.Where(p => p.EntryId.HasValue && p.InitializationFailure is null)
            .All(p => p.Timing?.TotalNs is not null);
        var result = new TournamentOfficialResult(executionId, stored.Result.ResultVersion, stored.NotificationId, timingVerified, players, now);
        if (attempt.Result is { } existing)
        {
            if (existing.ResultVersion > result.ResultVersion) return Disposition("ignored");
            bool sameScores = existing.Players.Select(p => (p.PlayerId, p.Score)).SequenceEqual(players.Select(p => (p.PlayerId, p.Score)));
            bool qualifierCorrection = state.Event is not null && fixture.Kind == "qualifier" && result.TimingVerified &&
                (result.ResultVersion > existing.ResultVersion || !existing.TimingVerified);
            bool main = state.Event is not null && state.Bracket is not null && fixture.Kind != "qualifier";
            if (main && !sameScores)
            {
                RecordMainConflict(state, fixture.GroupId, existing, result, "score-correction", now);
                return Disposition("ignored");
            }
            TournamentRecords.Require(sameScores || qualifierCorrection && result.ResultVersion > existing.ResultVersion,
                "이미 채택된 점수가 다른 결과와 충돌합니다.");
            var decision = state.Decisions.SingleOrDefault(d => d.GroupId == fixture.GroupId);
            if (main && decision is not null && result.TimingVerified && fixture.Kind == "tiebreak" &&
                decision.Rankings.Any(r => r.TiebreakResult?.ExecutionId == executionId && r.TimingNs.HasValue &&
                    result.Players.SingleOrDefault(p => p.EntryId == r.EntryId)?.Timing?.TotalNs != r.TimingNs))
            {
                RecordMainConflict(state, fixture.GroupId, existing, result, "timing-correction", now);
                return Disposition("ignored");
            }
            if ((existing.ResultVersion == result.ResultVersion && (existing.TimingVerified || !result.TimingVerified)) ||
                decision is not null || existing.TimingVerified && !result.TimingVerified)
                return Disposition("duplicate");
            if (qualifierCorrection && !TournamentCompetition.ReopenForCorrection(state, result)) return Disposition("ignored");
            attempt = attempt with { EarlierResults = [.. attempt.EarlierResults ?? [], existing] };
        }
        TournamentRecords.Require(!state.Attempts.Any(a => a.ExecutionId != executionId && a.FixtureId == attempt.FixtureId &&
            a.Purpose == "official" && a.State == "accepted"), "이미 다른 실행이 공식 차전으로 확정되었습니다.");
        if (attempt.ConnectionRetryPending) state.RecoveryEvents.Add(new(executionId, "reconnected", attempt.Reason, now));
        Replace(state, attempt with { State = "accepted", Result = result, CleanupConfirmed = true, RetryAfter = null,
            Reason = completeTiming ? null : "timing-incomplete", ConnectionRetryPending = false });
        if (fixture.Kind == "qualifier") TournamentCompetition.RefreshQualification(state);
        TournamentMainRounds.TryDecide(state, fixture.GroupId, now);
        return Disposition("accepted");
    }

    private static void RecordMainConflict(TournamentState state, Guid groupId, TournamentOfficialResult existing,
        TournamentOfficialResult offered, string reason, DateTimeOffset now)
    {
        if (!state.MainResultConflicts.Any(c => c.ExecutionId == offered.ExecutionId && c.OfferedVersion == offered.ResultVersion && c.Reason == reason))
            state.MainResultConflicts.Add(new(groupId, offered.ExecutionId, existing.ResultVersion, offered.ResultVersion, reason, now, offered));
    }

    public static TournamentAttempt? Invalidate(TournamentState state, Guid executionId, string reason,
        DateTimeOffset now, int maxAutomaticRetries, bool cleanupConfirmed)
    {
        var attempt = Attempt(state, executionId);
        if (!TournamentRecords.Pending(attempt)) return null;
        TournamentRecords.Require(cleanupConfirmed, "이전 실행의 종료를 확인해야 합니다.");
        bool mainReview = attempt.Purpose == "official" && state.Plan.Fixtures.Any(f => f.Id == attempt.FixtureId && f.Kind != "qualifier") &&
            TournamentMainRounds.RequiresReview(state);
        bool retry = attempt.Purpose == "official" && !mainReview && attempt.ReviewReason is null && attempt.RecoveryRetries < maxAutomaticRetries;
        Replace(state, attempt with { State = retry ? "invalid" : attempt.Purpose == "test" && attempt.ReviewReason is null ? "test-finished" : "needs-review",
            CleanupConfirmed = true, Reason = attempt.ReviewReason ?? reason, RetryAfter = null });
        state.RecoveryEvents.Add(new(executionId, "invalidated", attempt.ReviewReason ?? reason, now));
        if (!retry) return null;
        var replacement = Reserve(state, attempt.FixtureId, Guid.NewGuid(), "official", now, attempt.RecoveryRetries + 1);
        RecordReplacement(state, attempt with { Reason = attempt.ReviewReason ?? reason }, replacement, now, null);
        return replacement;
    }

    public static void RecheckTermination(TournamentState state, Guid executionId, Guid requestId, Guid administratorId, DateTimeOffset now)
    {
        if (state.RecoveryEvents.SingleOrDefault(e => e.RequestId == requestId) is { } previous)
        {
            TournamentRecords.Require(previous.Kind == "termination-recheck" && previous.ExecutionId == executionId &&
                previous.AdministratorId == administratorId, "종료 재확인 요청 ID가 충돌합니다.");
            return;
        }
        var attempt = Attempt(state, executionId);
        TournamentRecords.Require(requestId != Guid.Empty && administratorId != Guid.Empty && attempt.Purpose == "official" &&
            attempt.State == "needs-review" && !attempt.CleanupConfirmed && attempt.Result is null,
            "종료 확인이 필요한 공식 경기만 다시 확인할 수 있습니다.");
        // Reconcile the original, immutable execution identity. This never reserves a replacement.
        Replace(state, attempt with { State = "cancelling", RetryAfter = null });
        state.RecoveryEvents.Add(new(executionId, "termination-recheck", attempt.ReviewReason ?? attempt.Reason, now,
            AdministratorId: administratorId, RequestId: requestId));
    }

    public static void RecordReplacement(TournamentState state, TournamentAttempt previous, TournamentAttempt replacement,
        DateTimeOffset now, Guid? administratorId)
    {
        if (state.RecoveryEvents.Any(e => e.Kind == "replacement" && e.ExecutionId == replacement.ExecutionId)) return;
        state.RecoveryEvents.Add(new(replacement.ExecutionId, "replacement", previous.ReviewReason ?? previous.Reason ??
            (previous.Result is not null ? "timing-replay" : null), now, previous.ExecutionId, administratorId));
    }

    // A ranking stage calls this only when missing time observations actually
    // affect qualification or a decision match. The regular score legs remain.
    public static TournamentAttempt ReplayForTiming(TournamentState state, Guid executionId, Guid requestId,
        Guid[] tiedEntries, DateTimeOffset now)
    {
        if (state.Attempts.SingleOrDefault(a => a.RequestId == requestId) is { } existing)
        {
            TournamentRecords.Require(existing.FixtureId == Attempt(state, executionId).FixtureId && existing.Purpose == "official",
                "재실행 요청 ID가 충돌합니다.");
            return existing;
        }
        var attempt = Attempt(state, executionId);
        var fixture = state.Plan.Fixtures.Single(f => f.Id == attempt.FixtureId);
        TournamentRecords.Require(fixture.Kind != "qualifier" || state.Bracket is null, "확정된 대진의 예선 기록을 변경할 수 없습니다.");
        TournamentRecords.Require(attempt.State == "accepted" && attempt.CleanupConfirmed && attempt.Result is not null &&
            fixture.Kind is "qualifier" or "tiebreak" && tiedEntries.Length >= 1 && tiedEntries.Distinct().Count() == tiedEntries.Length &&
            attempt.Result.Players.Any(p => p.EntryId.HasValue && tiedEntries.Contains(p.EntryId.Value) && p.Timing?.TotalNs is null) &&
            !state.Decisions.Any(d => d.GroupId == fixture.GroupId), "시간 판정이 필요한 미확정 차전만 재실행할 수 있습니다.");
        Replace(state, attempt with { State = "invalid", Reason = "timing-replay" });
        if (fixture.Kind == "qualifier") state.Qualification = null;
        return Reserve(state, fixture.Id, requestId, "official", now, attempt.RecoveryRetries + 1);
    }

    private static void RequireTiebreak(TournamentState state, TournamentGroup group, TournamentRound round, TournamentSlot[] slots)
    {
        var results = Enumerable.Range(1, TournamentMainRounds.ExpectedLegs(round.Kind)).Select(leg => Accepted(state, group.Id, "regular", leg)).ToArray();
        TournamentRecords.Require(results.All(a => a?.Result is not null), "정규 차전 결과 확정 후 결정전을 진행하세요.");
        var scores = results.SelectMany(a => a!.Result!.Players).Where(p => p.EntryId.HasValue)
            .GroupBy(p => p.EntryId!.Value).ToDictionary(g => g.Key, g => g.Sum(p => (long)p.Score));
        var selected = slots.Select(state.EntryFor).Where(e => e.HasValue).Select(e => e!.Value).ToArray();
        TournamentRecords.Require(selected.Length >= 2 && selected.All(scores.ContainsKey) && selected.Select(e => scores[e]).Distinct().Count() == 1,
            "동점 참가자만 결정전에 출전할 수 있습니다.");
        var score = scores[selected[0]];
        int rank = 1 + scores.Values.Count(s => s > score);
        TournamentRecords.Require(rank <= (round.Kind == "final" ? 1 : group.AdvanceCount) &&
            scores.Count(p => p.Value == score) == selected.Length, "진출 또는 순위 배정에 해당하는 모든 동점자를 포함해야 합니다.");
        var selectedSubmissions = state.Plan.Submissions.Where(s => selected.Contains(s.EntryId)).Select(s => s.Id).ToHashSet();
        TournamentRecords.Require(!OverlappingTiebreaks(state, group.Id, selectedSubmissions)
            .Any(a => TournamentRecords.Pending(a) || a.State is "accepted" or "needs-review"),
            "동일 동점자의 결정전이 이미 예약되었거나 완료되었습니다.");
    }

    private static IEnumerable<TournamentAttempt> OverlappingTiebreaks(TournamentState state, Guid groupId, HashSet<Guid> submissions)
    {
        var fixtures = state.Plan.Fixtures.Where(f => f.GroupId == groupId && f.Kind == "tiebreak").Select(f => f.Id).ToHashSet();
        return state.Attempts.Where(a => a.Purpose == "official" && fixtures.Contains(a.FixtureId) &&
            a.Participants.Any(p => p.Tournament?.SubmissionId is { } submission && submissions.Contains(submission)));
    }
    private static TournamentAttempt? Accepted(TournamentState state, Guid groupId, string kind, int leg)
    {
        var fixture = state.Plan.Fixtures.SingleOrDefault(f => f.GroupId == groupId && f.Kind == kind && f.Leg == leg);
        return fixture is null ? null : state.Attempts.SingleOrDefault(a => a.FixtureId == fixture.Id && a.Purpose == "official" && a.State == "accepted");
    }

}
