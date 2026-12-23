using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;

internal static class TournamentMainRoundChecks
{
    public static async Task Run(ITournamentStore store, GameContent content, string mode)
    {
        int checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
            checks++;
        }
        var now = DateTimeOffset.UtcNow;
        var original = await TournamentCompetitionChecks.Create(store, content, 8, now);
        var id = original.Plan.Id;
        await store.ChangeAsync(id, s => { TournamentCompetition.ConfirmBracket(s, s.Revision, 42, now); return true; });
        async Task<TournamentState> Read() => (await store.GetAsync(id))!;
        async Task Schedule() => await store.ChangeAsync(id, s => { TournamentMainRounds.Schedule(s, now, Protocol.MaxConcurrentGames); return true; });
        async Task Complete(Guid executionId, int[] scores, long?[]? times = null, int version = 1)
        {
            await store.ChangeAsync(id, s =>
            {
                var attempt = TournamentTransitions.Attempt(s, executionId);
                TournamentTransitions.Adopt(s, executionId, Result(s, attempt, scores, times, now, version), null, now);
                TournamentTransitions.Finalized(s, executionId);
                return true;
            });
        }
        TournamentFixture Fixture(TournamentState state, TournamentAttempt attempt) => state.Plan.Fixtures.Single(f => f.Id == attempt.FixtureId);
        TournamentAttempt[] Reserved(TournamentState state) => state.Attempts.Where(a => a.Purpose == "official" && a.State == "reserved").ToArray();
        Guid[] Real(TournamentState state, TournamentAttempt attempt) => attempt.Participants
            .Where(p => p.Tournament!.SubmissionId.HasValue)
            .Select(p => state.Plan.Submissions.Single(s => s.Id == p.Tournament!.SubmissionId).EntryId).ToArray();
        var state = await Read();
        var quarter = state.Plan.Groups.Where(g => state.Plan.Rounds.Single(r => r.Id == g.RoundId).Kind == "quarterfinal")
            .OrderBy(g => g.Order).ToArray();
        var semifinal = state.Plan.Groups.Single(g => state.Plan.Rounds.Single(r => r.Id == g.RoundId).Kind == "semifinal");
        var final = state.Plan.Groups.Single(g => state.Plan.Rounds.Single(r => r.Id == g.RoundId).Kind == "final");
        Check((await store.MainRoundCandidatesAsync(now)).Contains(id), "Confirmed tournament was not discoverable.");
        await store.ChangeAsync(id, s => { TournamentMainRounds.Schedule(s, s.Plan.StartsAt.AddTicks(-1), 4); return true; });
        Check((await Read()).Attempts.Count == 0, "Main round started early.");

        for (int leg = 1; leg <= 2; leg++)
        {
            await Schedule();
            state = await Read();
            var batch = Reserved(state);
            Check(batch.Length == 2 && batch.All(a => Fixture(state, a).Leg == leg && Fixture(state, a).Kind == "regular") &&
                batch.Select(a => Fixture(state, a).MapId).Distinct().Count() == 1,
                "Quarterfinal groups did not share an identical map per leg.");
            var requestIds = batch.Select(a => a.RequestId).ToArray();
            await Schedule();
            Check(Reserved(await Read()).Select(a => a.RequestId).SequenceEqual(requestIds), "Repeated scheduling duplicated reservations.");
            foreach (var attempt in batch)
                await Complete(attempt.ExecutionId, Fixture(state, attempt).GroupId == quarter[0].Id ? [50, 40, 40, 30] : [40, 40, 40, 40]);
        }
        await Schedule();
        state = await Read();
        var ties = Reserved(state);
        var firstTie = ties.Single(a => Fixture(state, a).GroupId == quarter[0].Id);
        var secondTie = ties.Single(a => Fixture(state, a).GroupId == quarter[1].Id);
        var firstRegular = state.Attempts.First(a => Fixture(state, a).GroupId == quarter[0].Id && Fixture(state, a).Kind == "regular");
        var originalEntrants = Real(state, firstRegular);
        var firstTied = Real(state, firstTie);
        var secondTied = Real(state, secondTie);
        Check(ties.All(a => Fixture(state, a).Kind == "tiebreak") && Fixture(state, firstTie).MapId != Fixture(state, secondTie).MapId &&
            firstTied.ToHashSet().SetEquals(originalEntrants.Skip(1).Take(2)) && firstTie.Participants.Count(p => p.Tournament!.BotId.HasValue) == 2 &&
            secondTied.Length == 4 && secondTie.Participants.All(p => p.Tournament!.BotId is null),
            "Decision fixtures failed to isolate the two- or four-person tied group.");
        Check(TournamentCompetition.ConfirmedLayout(state).Slots.Count(s => s.GroupId == quarter[0].Id) == 4,
            "Additional decision-match bots changed the confirmed bracket.");

        // Four-way tie: the first two have equal decision score and time. Both
        // advance, but their exact downstream ranks are decided by receipt order.
        await Complete(secondTie.ExecutionId, [50, 50, 50, 20], [12, 12, 15, 10]);
        state = await Read();
        var secondDecision = state.Decisions.Single(d => d.GroupId == quarter[1].Id);
        var early = state.Plan.Submissions.Where(s => secondTied.Take(2).Contains(s.EntryId)).OrderBy(s => s.SubmissionOrder).ToArray();
        Check(secondDecision.Basis == "submission-order" && secondDecision.Rankings.Single(r => r.Rank == 1).EntryId == early[0].EntryId &&
            secondDecision.Rankings.Single(r => r.Rank == 2).EntryId == early[1].EntryId && secondDecision.Results.Length == 3,
            "Decision-match time and receipt order did not determine downstream slots.");

        await Complete(firstTie.ExecutionId, [30, 30], [null, 12]);
        state = await Read();
        var progress = TournamentMainRounds.Progress(state, now).Single(g => g.GroupId == quarter[0].Id);
        Check(progress.State == "timing-missing" && progress.MissingTiming.SequenceEqual(new[] { firstTied[0] }) &&
            progress.Fixtures.Single(f => f.ExecutionId == firstTie.ExecutionId).CanRetry &&
            !state.Decisions.Any(d => d.GroupId == quarter[0].Id), "Missing time was treated as a valid comparison.");
        await Schedule();
        Check(Reserved(await Read()).Length == 0, "Semi-final began before every quarterfinal decision was complete.");
        var retryId = Guid.NewGuid();
        var replay = await store.ChangeAsync(id, s => TournamentMainRounds.Retry(s, firstTie.ExecutionId, retryId, now));
        Check((await store.ChangeAsync(id, s => TournamentMainRounds.Retry(s, firstTie.ExecutionId, retryId, now))).ExecutionId == replay.ExecutionId &&
            replay.FixtureId == firstTie.FixtureId && replay.ExecutionId != firstTie.ExecutionId, "Decision replay was not idempotent.");
        state = await Read();
        Check(TournamentTransitions.Attempt(state, firstTie.ExecutionId).State == "invalid" &&
            state.Execution(replay).Map.Id == state.Execution(firstTie).Map.Id &&
            state.Execution(replay).Tournament!.Seed == state.Execution(firstTie).Tournament!.Seed &&
            replay.Participants.Select(p => (p.StartSlot, p.Source.Sha256)).SequenceEqual(firstTie.Participants.Select(p => (p.StartSlot, p.Source.Sha256))),
            "Decision replay changed inputs or retained the invalid official result.");
        await Complete(replay.ExecutionId, [30, 30], [10, 20]);
        state = await Read();
        var firstDecision = state.Decisions.Single(d => d.GroupId == quarter[0].Id);
        Check(firstDecision.Basis == "tiebreak-time" && firstDecision.Rankings.Single(r => r.Rank == 1).EntryId == originalEntrants[0] &&
            firstDecision.Rankings.Single(r => r.Rank == 2).EntryId == firstTied[0] &&
            firstDecision.Rankings.Single(r => r.EntryId == firstTied[0]).TimingNs == 10 &&
            firstDecision.Results.Any(r => r.ExecutionId == replay.ExecutionId) && firstDecision.Results.All(r => r.ExecutionId != firstTie.ExecutionId),
            "The wrong entrant or invalid decision evidence advanced.");

        for (int leg = 1; leg <= 3; leg++)
        {
            await Schedule();
            state = await Read();
            var attempt = Reserved(state).Single();
            Check(Fixture(state, attempt).GroupId == semifinal.Id && Fixture(state, attempt).Leg == leg &&
                Real(state, attempt).ToHashSet().SetEquals(firstDecision.Rankings.Where(r => r.Rank <= 2).Concat(secondDecision.Rankings.Where(r => r.Rank <= 2)).Select(r => r.EntryId)),
                "Semi-final participants did not match the confirmed advancement slots.");
            await Complete(attempt.ExecutionId, [40, 30, 30, 30]);
        }
        await Schedule();
        state = await Read();
        var semiTie = Reserved(state).Single();
        Check(Real(state, semiTie).Length == 3 && semiTie.Participants.Count(p => p.Tournament!.BotId.HasValue) == 1,
            "Three-way tie did not contain exactly the tied entrants and one bot.");
        await Complete(semiTie.ExecutionId, [40, 30, 20], [null, null, null]);
        state = await Read();
        var semiDecision = state.Decisions.Single(d => d.GroupId == semifinal.Id);
        Check(semiDecision.Basis == "tiebreak-score" && semiDecision.Rankings.All(r => r.TimingNs is null),
            "Decision score alone did not settle a three-way tie with missing timing.");

        Guid finalThird = Guid.Empty;
        for (int leg = 1; leg <= 3; leg++)
        {
            await Schedule();
            state = await Read();
            var attempt = Reserved(state).Single();
            Check(Fixture(state, attempt).GroupId == final.Id && Fixture(state, attempt).Leg == leg &&
                attempt.Participants.Length == 2 && attempt.Participants.Select(p => p.StartSlot).SequenceEqual(new[] { 0, 3 }) &&
                attempt.Participants.All(p => p.Tournament!.BotId is null), "Final was not an opposite-corner 1:1 match.");
            if (leg == 3)
            {
                var previous = state.Attempts.Where(a => a.State == "accepted" && Fixture(state, a).GroupId == final.Id).Select(a => a.ExecutionId).ToArray();
                var recovery = await store.ChangeAsync(id, s => TournamentTransitions.Invalidate(s, attempt.ExecutionId, "server-shutdown", now, 1, true));
                Check(recovery is not null && recovery.FixtureId == attempt.FixtureId, "Final third leg was not automatically recovered.");
                var administrator = Guid.NewGuid(); var recheckId = Guid.NewGuid();
                await store.ChangeAsync(id, s => { TournamentTransitions.RequestReview(s, recovery!.ExecutionId, "resource-cleanup-unconfirmed", false); return true; });
                int beforeRecheck = (await Read()).Attempts.Count;
                await store.ChangeAsync(id, s => { TournamentTransitions.RecheckTermination(s, recovery!.ExecutionId, recheckId, administrator, now); return true; });
                await store.ChangeAsync(id, s => { TournamentTransitions.RecheckTermination(s, recovery!.ExecutionId, recheckId, administrator, now); return true; });
                state = await Read();
                Check(state.Attempts.Count == beforeRecheck && TournamentTransitions.Attempt(state, recovery!.ExecutionId).State == "cancelling" &&
                    state.RecoveryEvents.Count(e => e.RequestId == recheckId && e.AdministratorId == administrator) == 1,
                    "Termination recheck did not retain the execution identity or was recorded twice.");
                bool rejected = false;
                try { await store.ChangeAsync(id, s => { TournamentTransitions.RecheckTermination(s, previous[0], Guid.NewGuid(), administrator, now); return true; }); }
                catch (ServiceFault fault) when (fault.Status == 409) { rejected = true; }
                Check(rejected, "Termination recheck accepted an already completed official game.");
                // A second failure is operator-retryable after cleanup, without
                // touching the accepted first and second legs.
                await store.ChangeAsync(id, s => TournamentTransitions.Invalidate(s, recovery!.ExecutionId, "server-shutdown", now, 1, true));
                state = await Read();
                Check(previous.Length == 2 && previous.All(executionId => TournamentTransitions.Attempt(state, executionId).State == "accepted") &&
                    TournamentMainRounds.Progress(state, now).Single(g => g.GroupId == final.Id).Fixtures.Any(f => f.CanRetry),
                    "Final recovery lost completed earlier legs or a recoverable execution.");
                attempt = await store.ChangeAsync(id, s =>
                {
                    var failed = TournamentTransitions.Attempt(s, recovery!.ExecutionId);
                    var replacement = TournamentMainRounds.Retry(s, failed.ExecutionId, Guid.NewGuid(), now);
                    TournamentTransitions.RecordReplacement(s, failed, replacement, now, administrator);
                    return replacement;
                });
                Check((await Read()).RecoveryEvents.Any(e => e.ExecutionId == attempt.ExecutionId && e.PreviousExecutionId == recovery!.ExecutionId && e.AdministratorId == administrator),
                    "Manual recovery did not preserve the original attempt and administrator.");
                finalThird = attempt.ExecutionId;
            }
            await Complete(attempt.ExecutionId, [10, 10]);
        }
        await Schedule();
        state = await Read();
        var finalTie = Reserved(state).Single();
        Check(finalTie.Participants.Length == 2 && Fixture(state, finalTie).Kind == "tiebreak" &&
            state.Plan.Fixtures.Where(f => f.Kind == "tiebreak").Select(f => f.MapId).Distinct().Count() == 4,
            "Final decision match reused a map or added bots.");
        await Complete(finalTie.ExecutionId, [20, 20], [12, 12]);
        state = await Read();
        var finalDecision = state.Decisions.Single(d => d.GroupId == final.Id);
        var champion = state.Plan.Submissions.Where(s => Real(state, finalTie).Contains(s.EntryId)).OrderBy(s => s.SubmissionOrder).First();
        Check(finalDecision.Basis == "submission-order" && finalDecision.Rankings.Single(r => r.Rank == 1).EntryId == champion.EntryId &&
            finalDecision.Results.Length == 4 && finalDecision.Results.Any(r => r.ExecutionId == finalThird) && state.MainCompletedAt.HasValue &&
            !(await store.MainRoundCandidatesAsync(now)).Contains(id),
            "Final decision did not certify the champion and close the tournament.");
        await Schedule();
        Check((await Read()).Revision == state.Revision, "Completed tournament started additional games.");

        // A later contradictory record must not quietly alter completed
        // decisions or any previously allocated entrant.
        await Complete(finalTie.ExecutionId, [20, 20], [12, 13], version: 2);
        state = await Read();
        Check(state.MainResultConflicts.Count == 1 && TournamentMainRounds.RequiresReview(state) &&
            state.Decisions.Single(d => d.GroupId == final.Id).Rankings.Single(r => r.Rank == 1).EntryId == champion.EntryId,
            "A late timing correction changed the certified champion.");

        // Scores tied entirely below the advancement boundary require no
        // decision match, even if no timing observations are available.
        var lower = await TournamentCompetitionChecks.Create(store, content, 8, now);
        await store.ChangeAsync(lower.Plan.Id, s =>
        {
            TournamentCompetition.ConfirmBracket(s, s.Revision, 13, now);
            for (int leg = 1; leg <= 2; leg++)
            {
                TournamentMainRounds.Schedule(s, now, 4);
                foreach (var attempt in Reserved(s))
                {
                    TournamentTransitions.Adopt(s, attempt.ExecutionId, Result(s, attempt, [50, 45, 10, 10], [null, null, null, null], now), null, now);
                    TournamentTransitions.Finalized(s, attempt.ExecutionId);
                }
            }
            Check(s.Decisions.Count == 2 && s.Decisions.All(d => d.Basis == "score" && d.Rankings.Count(r => r.Rank == 3) == 2) &&
                s.Plan.Fixtures.All(f => f.Kind == "regular"), "Eliminated tied entrants were forced into an unnecessary decision match.");
            return true;
        });
        // With eight first-round groups, four completed groups can fill a
        // later group while the other four are still waiting. The round
        // barrier also applies to direct reservation calls.
        var larger = await TournamentCompetitionChecks.Create(store, content, 17, now);
        await store.ChangeAsync(larger.Plan.Id, s =>
        {
            TournamentCompetition.ConfirmBracket(s, s.Revision, 13, now);
            TournamentMainRounds.Schedule(s, now, 4);
            foreach (var attempt in Reserved(s))
            {
                var entrants = Real(s, attempt);
                var scores = Enumerable.Range(0, entrants.Length).Select(i => 100 - i * 10).ToArray();
                TournamentTransitions.Adopt(s, attempt.ExecutionId, Result(s, attempt, scores, null, now), null, now);
                TournamentTransitions.Finalized(s, attempt.ExecutionId);
                var decision = s.Decisions.Single(d => d.GroupId == Fixture(s, attempt).GroupId);
                Check(attempt.Participants.Any(p => p.Tournament!.BotId.HasValue) &&
                    decision.Rankings.Single(r => r.Rank == 1).EntryId == entrants[0] && decision.Rankings.Length == entrants.Length,
                    "A higher-scoring bot consumed a regular-round advancement position.");
            }
            return true;
        });
        var partial = (await store.GetAsync(larger.Plan.Id))!;
        var readyGroup = partial.Plan.Groups.First(g => partial.Plan.Rounds.Single(r => r.Id == g.RoundId).Kind == "quarterfinal");
        var readyFixture = partial.Plan.Fixtures.Single(f => f.GroupId == readyGroup.Id && f.Leg == 1);
        Check(readyFixture.SlotIds.All(slotId => partial.EntryFor(partial.Plan.Slots.Single(s => s.Id == slotId)).HasValue),
            "Expected a fully assigned downstream group for the round barrier check.");
        try
        {
            await store.ChangeAsync(larger.Plan.Id, s => TournamentTransitions.Reserve(s, readyFixture.Id, Guid.NewGuid(), "official", now));
            throw new Exception("A direct reservation bypassed the round barrier.");
        }
        catch (ServiceFault) { checks++; }
        Console.WriteLine($"Tournament stage 5 {mode}: {checks} checks passed (main rounds, 2/3/4-way ties, timing, receipt order, recovery and champion).");
    }

    private static GameRecordHeader Result(TournamentState state, TournamentAttempt attempt, int[] scores, long?[]? times,
        DateTimeOffset now, int version = 1)
    {
        var request = state.Execution(attempt);
        var real = request.Participants.Where(p => p.Tournament!.SubmissionId.HasValue).Select((p, i) => (p, i))
            .ToDictionary(pair => pair.p.PlayerId, pair => pair.i);
        var result = new FinalExecutionResult
        {
            ContractVersion = Protocol.Version, MatchId = attempt.ExecutionId, ResultVersion = version,
            Outcome = "finished", Reason = "coins-collected",
            Recording = new() { Status = "complete", Key = attempt.ExecutionId.ToString(), DurableThroughSeq = 10 },
            Scores = request.Participants.Select(p => new ParticipantScore(p.PlayerId, real.TryGetValue(p.PlayerId, out int index) ? scores[index] : 5000)).ToArray(),
            OfficialTiming = request.Participants.Select(p =>
            {
                long? ns = real.TryGetValue(p.PlayerId, out int index) && times is not null ? times[index] : 100;
                return ns.HasValue ? new ParticipantOfficialTiming(p.PlayerId, p.RunId, 1, 1, 0, ns.Value, ns.Value) :
                    new ParticipantOfficialTiming(p.PlayerId, p.RunId, 1, 0, 0, 0, null);
            }).ToArray()
        };
        var ingestion = new GameIngestionState("complete", null, null, now, ScoreVerified: true);
        return new(new(request, now), new("finished"), request.Participants.Select(p => new GameParticipant(p)).ToArray(), 10,
            new(result, "verified", now, Guid.NewGuid(), ingestion), ingestion);
    }
}
