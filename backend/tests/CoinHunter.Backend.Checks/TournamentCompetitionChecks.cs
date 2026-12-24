using System.Text.Json;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Operations.Api.Services;

internal static class TournamentCompetitionChecks
{
    public static async Task Run(ITournamentStore store, GameContent content, string mode)
    {
        int checks = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new Exception(message);
            checks++;
        }
        async Task Reject(Func<Task> action)
        {
            try { await action(); }
            catch (ServiceFault) { checks++; return; }
            throw new Exception("Invalid qualification or bracket operation was accepted.");
        }

        var now = DateTimeOffset.UtcNow;
        async Task<TournamentState> Read(Guid id) => (await store.GetAsync(id))!;
        Task<TournamentState> Create(int count) => TournamentCompetitionChecks.Create(store, content, count, now);

        foreach (var (count, groups) in new[] { (7, 0), (8, 4), (9, 6), (15, 6), (17, 12), (64, 22) })
        {
            var state = await Create(count);
            if (count < 8)
            {
                await Reject(() => store.ChangeAsync(state.Plan.Id, s =>
                {
                    TournamentCompetition.ConfirmBracket(s, s.Revision, 42, now);
                    return true;
                }));
                Check(!TournamentCompetition.ReadyForBracket(state) && state.Attempts.Count == 0, "Seven entrants incorrectly qualified.");
                continue;
            }
            var preview = TournamentCompetition.BuildBracket(state, 42);
            var firstRound = preview.Groups.First().RoundId;
            var firstSlots = preview.Slots.Where(s => preview.Groups.Any(g => g.Id == s.GroupId && g.RoundId == firstRound)).ToArray();
            var realCounts = firstSlots.GroupBy(s => s.GroupId).Select(g => g.Count(s => s.EntryId.HasValue)).ToArray();
            Check(preview.Groups.Length == groups && realCounts.Max() - realCounts.Min() <= 1 && realCounts.Min() >= 2 &&
                firstSlots.Where(s => s.EntryId.HasValue).Select(s => s.EntryId).Distinct().Count() == count,
                $"Unbalanced or duplicate draw for {count} entrants.");
            var final = preview.Groups.Single(g => state.Plan.Rounds.Single(r => r.Id == g.RoundId).Kind == "final");
            Check(preview.Slots.Where(s => s.GroupId == final.Id).Select(s => s.StartSlot).SequenceEqual(new[] { 0, 3 }) &&
                preview.Slots.Where(s => s.GroupId == final.Id).All(s => s.FromGroupId.HasValue && s.BotId is null),
                "Final was not an opposite-corner two-player match.");
            Check(JsonSerializer.Serialize(preview, Protocol.JsonOptions) ==
                JsonSerializer.Serialize(TournamentCompetition.BuildBracket(state, 42), Protocol.JsonOptions), "Preview changed for the same seed and input.");
            if (count == 8)
            {
                var missing = state.Plan.Maps.Last();
                await store.ChangeAsync(state.Plan.Id, s => { s.Plan = s.Plan with { Maps = s.Plan.Maps.Where(m => m.Id != missing.Id).ToArray() }; return true; });
                await Reject(() => store.ChangeAsync(state.Plan.Id, s => { TournamentCompetition.ConfirmBracket(s, s.Revision, 42, now); return true; }));
                await store.ChangeAsync(state.Plan.Id, s => { s.Plan = s.Plan with { Maps = [.. s.Plan.Maps, missing] }; return true; });
                await Reject(() => store.ChangeAsync(state.Plan.Id, s => { TournamentCompetition.ConfirmBracket(s, state.Revision, 42, now); return true; }));
                state = await Read(state.Plan.Id);
            }
            await store.ChangeAsync(state.Plan.Id, s => { TournamentCompetition.ConfirmBracket(s, state.Revision, 42, now); return true; });
            var confirmed = await Read(state.Plan.Id);
            Check(confirmed.Bracket?.Seed == 42 && JsonSerializer.Serialize(TournamentCompetition.ConfirmedLayout(confirmed), Protocol.JsonOptions) ==
                JsonSerializer.Serialize(preview, Protocol.JsonOptions), "The stored bracket differed from its preview.");
            await store.ChangeAsync(state.Plan.Id, s => { TournamentCompetition.ConfirmBracket(s, state.Revision, 42, now); return true; });
            Check((await Read(state.Plan.Id)).Revision == confirmed.Revision, "Repeated bracket confirmation changed the official draw.");
        }

        var eventState = await Create(65);
        var eventId = eventState.Plan.Id;
        await Reject(() => store.ChangeAsync(eventId, s => { TournamentCompetition.ConfirmBracket(s, s.Revision, 42, now); return true; }));
        Check((await store.QualificationCandidatesAsync(now)).Contains(eventId), "Due qualification was not discoverable.");
        await store.ChangeAsync(eventId, s => { TournamentCompetition.ScheduleQualification(s, s.Plan.StartsAt.AddTicks(-1), 4); return true; });
        Check((await Read(eventId)).Attempts.Count == 0, "Qualification started before the scheduled time.");
        await store.ChangeAsync(eventId, s => { TournamentCompetition.ScheduleQualification(s, now, 4); return true; });
        eventState = await Read(eventId);
        Check(eventState.Plan.Fixtures.Length == 65 && eventState.Attempts.Count == 4 &&
            eventState.Attempts.All(a => a.Participants.Count(p => p.Tournament!.SubmissionId.HasValue) == 1 &&
                a.Participants.Count(p => p.Tournament!.BotId.HasValue) == 3), "Qualification was not split into one entrant and three bots per game.");
        var firstRequests = eventState.Attempts.Select(a => a.RequestId).ToArray();
        await store.ChangeAsync(eventId, s => { TournamentCompetition.ScheduleQualification(s, now, 4); return true; });
        Check((await Read(eventId)).Attempts.Select(a => a.RequestId).SequenceEqual(firstRequests), "Restarted scheduling duplicated in-flight reservations.");
        var entriesByOrder = eventState.Plan.Submissions.ToDictionary(s => s.EntryId, s => s.SubmissionOrder);
        Guid Entry(TournamentState state, TournamentAttempt attempt) => state.Plan.Submissions.Single(s =>
            s.Id == attempt.Participants.Single(p => p.Tournament!.SubmissionId.HasValue).Tournament!.SubmissionId).EntryId;
        GameRecordHeader Result(TournamentState state, TournamentAttempt attempt, int score, bool timing, int version = 1)
        {
            var request = state.Execution(attempt);
            var result = new FinalExecutionResult
            {
                ContractVersion = Protocol.Version, MatchId = attempt.ExecutionId, ResultVersion = version, Outcome = "finished", Reason = "coins-collected",
                Recording = new() { Status = timing ? "complete" : "partial", Key = attempt.ExecutionId.ToString(), DurableThroughSeq = 10 },
                Scores = request.Participants.Select(p => new ParticipantScore(p.PlayerId, p.Tournament!.SubmissionId.HasValue ? score : 5000)).ToArray(),
                OfficialTiming = timing ? request.Participants.Select(p => new ParticipantOfficialTiming(p.PlayerId, p.RunId, 1, 1, 0, 12000000, 12000000)).ToArray() : null
            };
            var ingestion = new GameIngestionState(timing ? "complete" : "recording-unverified", null, null, now, ScoreVerified: true);
            return new(new(request, now), new("finished"), request.Participants.Select(p => new GameParticipant(p)).ToArray(), 10,
                new(result, timing ? "verified" : "imported", now, timing ? Guid.NewGuid() : null, ingestion), ingestion);
        }

        // Use verified synthetic game DB receipts to exercise all 65 scheduling
        // transactions without running 65 full-length games in the regression suite.
        while (eventState.Attempts.Count(a => a.State == "accepted") < 65)
        {
            await store.ChangeAsync(eventId, s =>
            {
                var batch = s.Attempts.Where(a => a.State == "reserved").ToArray();
                Check(batch.Length is >= 1 and <= 4, "Unexpected qualification reservation window.");
                foreach (var attempt in batch)
                {
                    var order = entriesByOrder[Entry(s, attempt)];
                    var request = s.Execution(attempt);
                    Check(request.Map.Id == eventState.Execution(eventState.Attempts[0]).Map.Id &&
                        request.Tournament!.Seed == 2468 && request.Participants[0].StartSlot == 0 &&
                        request.Participants.Skip(1).Select(p => p.Tournament!.BotId).SequenceEqual(s.Plan.Bots.Select(b => (Guid?)b.Id)),
                        "Qualification changed its map, seed, start position or bots between batches.");
                    // A missing observation within the fully selected score group
                    // does not need replay. Only the cutoff group needs it.
                    TournamentTransitions.Adopt(s, attempt.ExecutionId, Result(s, attempt, order <= 63 ? 1000 : 300, order != 1 && order != 65), null, now);
                    TournamentTransitions.Finalized(s, attempt.ExecutionId);
                }
                TournamentCompetition.ScheduleQualification(s, now, 4);
                return true;
            });
            eventState = await Read(eventId);
        }
        var last = eventState.Plan.Submissions.Single(s => s.SubmissionOrder == 65).EntryId;
        var preceding = eventState.Plan.Submissions.Single(s => s.SubmissionOrder == 64).EntryId;
        Check(eventState.Qualification is null && TournamentCompetition.QualificationProgress(eventState).MissingTiming.SequenceEqual(new[] { last }),
            "Missing time outside the qualifying cutoff blocked the ranking, or a missing cutoff observation was accepted.");
        var replayId = Guid.NewGuid();
        var replay = await store.ChangeAsync(eventId, s => TournamentCompetition.RetryQualification(s, last, replayId, now));
        Check((await store.ChangeAsync(eventId, s => TournamentCompetition.RetryQualification(s, last, replayId, now))).ExecutionId == replay.ExecutionId,
            "Qualification replay was not idempotent.");
        await store.ChangeAsync(eventId, s =>
        {
            TournamentTransitions.Adopt(s, replay.ExecutionId, Result(s, replay, 300, true), null, now);
            TournamentTransitions.Finalized(s, replay.ExecutionId);
            return true;
        });
        eventState = await Read(eventId);
        var ranks = eventState.Qualification!.Rankings;
        Check(ranks.Count(r => r.Selected) == 64 && ranks.Single(r => r.EntryId == preceding) is { Selected: true, Rank: 64, SubmissionOrder: 64 } &&
            ranks.Single(r => r.EntryId == last) is { Selected: false, Rank: 65, SubmissionOrder: 65 } &&
            ranks.Where(r => r.Score == 1000).All(r => r.TimingNs is null && r.SubmissionOrder is null),
            "The 64th-place tie did not use receipt order exactly at the cutoff.");
        Check(!(await store.QualificationCandidatesAsync(now)).Contains(eventId), "Completed qualification continued to queue.");
        await store.ChangeAsync(eventId, s =>
        {
            TournamentTransitions.Adopt(s, replay.ExecutionId, Result(s, replay, 400, true, 2), null, now);
            return true;
        });
        eventState = await Read(eventId);
        Check(eventState.Qualification!.Rankings.Single(r => r.EntryId == last).Selected &&
            !eventState.Qualification.Rankings.Single(r => r.EntryId == preceding).Selected &&
            TournamentTransitions.Attempt(eventState, replay.ExecutionId).EarlierResults?.Length == 1,
            "A corrected result did not recompute the qualification cutoff or preserve prior evidence.");
        await store.ChangeAsync(eventId, s => { TournamentCompetition.ConfirmBracket(s, eventState.Revision, 99, now); return true; });
        eventState = await Read(eventId);
        Check(eventState.Bracket is not null && eventState.Attempts.Count(a => a.State == "accepted") == 65 &&
            TournamentCompetition.ConfirmedLayout(eventState).Slots.Where(s => s.EntryId.HasValue).Select(s => s.EntryId!.Value)
                .ToHashSet().SetEquals(eventState.Qualification!.Rankings.Where(r => r.Selected).Select(r => r.EntryId)),
            "Confirmed main bracket did not contain exactly the selected entrants.");
        await store.ChangeAsync(eventId, s =>
        {
            TournamentTransitions.Adopt(s, replay.ExecutionId, Result(s, replay, 200, true, 3), null, now);
            return true;
        });
        eventState = await Read(eventId);
        Check(eventState.Bracket is null && eventState.Plan.Fixtures.Length == 65 &&
            eventState.Qualification!.Rankings.Single(r => r.EntryId == preceding).Selected,
            "A corrected qualifier result left a stale unplayed bracket confirmed.");
        await store.ChangeAsync(eventId, s => { TournamentCompetition.ConfirmBracket(s, eventState.Revision, 101, now); return true; });
        Check((await store.ChangeAsync(eventId, s => TournamentCompetition.RetryQualification(s, last, replayId, now))).ExecutionId == replay.ExecutionId,
            "A retry of an already accepted request was rejected after bracket confirmation.");
        await Reject(() => store.ChangeAsync(eventId, s => TournamentCompetition.RetryQualification(s, preceding, replayId, now)));
        await store.ChangeAsync(eventId, s =>
        {
            TournamentMainRounds.Schedule(s, now, 4);
            var firstMissing = s.Plan.Submissions.Single(submission => submission.SubmissionOrder == 1).EntryId;
            var qualifier = s.Attempts.Single(a => a.Result?.Players.Any(p => p.EntryId == firstMissing) == true);
            var selection = s.Qualification!.Rankings.Where(r => r.Selected).Select(r => r.EntryId).ToHashSet();
            var corrected = Result(s, qualifier, 1000, true, 2);
            var disposition = TournamentTransitions.Adopt(s, qualifier.ExecutionId, corrected, null, now);
            Check(disposition == "accepted" && !s.QualificationReviewRequired &&
                TournamentMainRounds.CanSchedule(s, now) && selection.SetEquals(s.Qualification!.Rankings.Where(r => r.Selected).Select(r => r.EntryId)) &&
                s.Qualification.Rankings.Single(r => r.EntryId == firstMissing).Result.Version == 2,
                "Harmless qualifier correction halted an already reserved main bracket.");
            // Synthetic material correction exercises the guarded recovery path.
            TournamentTransitions.Adopt(s, replay.ExecutionId, Result(s, replay, 500, true, 4), null, now);
            Check(s.QualificationReviewRequired && s.QualificationConflicts.Count == 1 && !TournamentMainRounds.CanSchedule(s, now),
                "Material correction did not preserve the existing bracket for review.");
            return true;
        });
        var spectators = new TournamentSpectatingService(new TournamentEventService(store, null!, null!, null!, null!, content, null!), null!);
        var reviewGame = await spectators.Require(eventId, replay.ExecutionId, Guid.NewGuid(), default);
        Check(reviewGame.Game.ReviewRequired && !reviewGame.Game.ReplayAvailable,
            "A qualifier result under review was exposed as a replayable official result.");
        await Reject(() => spectators.Replay(reviewGame, 0, null, default));
        await store.ChangeAsync(eventId, s =>
        {
            var administrator = Guid.NewGuid();
            var fenceRequest = Guid.NewGuid();
            TournamentCompetition.ResolveReview(s, fenceRequest, administrator, s.Revision, "fence-main", "Check corrected entrant", now);
            var main = s.Attempts.Where(a => a.State == "cancelling").ToArray();
            Check(main.Length == 4, "Qualification review did not fence the reserved main attempts.");
            foreach (var attempt in main)
            {
                TournamentTransitions.Invalidate(s, attempt.ExecutionId, "server-shutdown", now, 0, cleanupConfirmed: true);
                TournamentTransitions.Finalized(s, attempt.ExecutionId);
            }
            var rebuildRequest = Guid.NewGuid();
            TournamentCompetition.ResolveReview(s, rebuildRequest, administrator, s.Revision, "rebuild-qualification", "Use corrected entrant", now);
            TournamentCompetition.ResolveReview(s, rebuildRequest, administrator, s.Revision, "rebuild-qualification", "Use corrected entrant", now);
            Check(!s.QualificationReviewRequired && s.ReviewResolutions.Count == 2 && s.Qualification!.Rankings.Single(r => r.EntryId == last).Selected &&
                TournamentCompetition.ConfirmedLayout(s).Slots.Where(slot => slot.EntryId.HasValue).Select(slot => slot.EntryId!.Value)
                    .ToHashSet().SetEquals(s.Qualification.Rankings.Where(r => r.Selected).Select(r => r.EntryId)),
                "Reviewed qualifier correction did not rebuild the selected bracket idempotently.");
            TournamentMainRounds.Schedule(s, now, 4);
            Check(s.Attempts.Count(a => a.State == "reserved" && a.Number == 2) == 4 &&
                main.All(a => TournamentTransitions.Attempt(s, a.ExecutionId).State == "invalid"),
                "Rebuilt bracket did not reserve new executions after confirmed cleanup.");
            return true;
        });

        var extra = await Create(67);
        await store.ChangeAsync(extra.Plan.Id, additional =>
        {
            TournamentCompetition.ScheduleQualification(additional, now, 4);
            var extraOrders = additional.Plan.Submissions.ToDictionary(s => s.EntryId, s => s.SubmissionOrder);
            var failed = additional.Attempts[0];
            var failedEntry = Entry(additional, failed);
            TournamentTransitions.Invalidate(additional, failed.ExecutionId, "server-shutdown", now, 0, cleanupConfirmed: true);
            Check(TournamentCompetition.QualificationProgress(additional).RetryableEntries.SequenceEqual(new[] { failedEntry }),
                "A failed qualifier with confirmed cleanup was unavailable for administrator retry.");
            TournamentCompetition.RetryQualification(additional, failedEntry, Guid.NewGuid(), now);
            while (additional.Attempts.Count(a => a.State == "accepted") < 67)
            {
                foreach (var attempt in additional.Attempts.Where(a => a.State == "reserved").ToArray())
                {
                    var order = extraOrders[Entry(additional, attempt)];
                    int score = order <= 63 ? 1000 : order <= 65 ? 300 : 100;
                    TournamentTransitions.Adopt(additional, attempt.ExecutionId, Result(additional, attempt, score, order <= 65), null, now);
                    TournamentTransitions.Finalized(additional, attempt.ExecutionId);
                }
                TournamentCompetition.ScheduleQualification(additional, now, 4);
            }
            return true;
        });
        var additional = await Read(extra.Plan.Id);
        var eliminated = additional.Qualification!.Rankings.Where(r => r.Score == 100).ToArray();
        Check(eliminated.Length == 2 && eliminated.All(r => !r.Selected && r.Rank == 66 && r.TimingNs is null && r.SubmissionOrder is null) &&
            TournamentCompetition.QualificationProgress(additional).MissingTiming.Length == 0,
            "Participants already outside the cutoff were unnecessarily separated or replayed.");
        var orders = additional.Plan.Submissions.ToDictionary(s => s.EntryId, s => s.SubmissionOrder);
        var failureCorrections = additional.Attempts.Where(a => a.State == "accepted" &&
            a.Result!.Players.Any(p => p.EntryId is { } entry && orders[entry] > 63)).ToDictionary(a => a.ExecutionId, a =>
            a.Result! with { Players = a.Result!.Players.Select(p => p.EntryId is { } entry
                ? p with { Score = 0, InitializationFailure = orders[entry] == 64 ? null : "initialize:exception" }
                : p).ToArray() });
        var failureRanking = TournamentCompetition.QualificationProgress(additional, failureCorrections);
        Check(failureRanking.Selection is { } selected && selected.Rankings.Single(r => orders[r.EntryId] == 64).Selected &&
            selected.Rankings.Where(r => orders[r.EntryId] > 64).All(r => !r.Selected) && failureRanking.MissingTiming.Length == 0,
            "Zero-call failed entrants outranked a successfully initialized qualifier.");
        Console.WriteLine($"Tournament stage 4 {mode}: {checks} checks passed (bracket sizes, reservation batches, cutoff, replay and corrected result).");
    }

    internal static async Task<TournamentState> Create(ITournamentStore store, GameContent content, int count, DateTimeOffset now)
    {
        var entries = Enumerable.Range(1, count).Select(i => new TournamentEntry(Guid.NewGuid(), Guid.NewGuid(), $"Entrant {i}")).ToArray();
        SourceReference Source(Guid id) => new() { SourceKey = id, ByteLength = 1, Sha256 = new string('a', 64) };
        var submissions = entries.Select((entry, index) =>
        {
            var id = Guid.NewGuid();
            return new TournamentSubmission(id, entry.Id, Guid.NewGuid().ToString(), 1, entry.Nickname, "javascript",
                Source(id), now.AddMinutes(-2), index + 1);
        }).ToArray();
        var bots = Enumerable.Range(1, 3).Select(i =>
        {
            var id = Guid.NewGuid();
            return new TournamentBot(id, $"Bot {i}", "javascript", Source(id));
        }).ToArray();
        var rounds = new[] { "qualifier", "round16", "quarterfinal", "semifinal", "final" }
            .Select((kind, index) => new TournamentRound(Guid.NewGuid(), kind, index)).ToArray();
        var plan = new TournamentPlan(Guid.NewGuid(), Guid.NewGuid(), $"Competition check {count}", now.AddMinutes(-1), now.AddSeconds(-30),
            entries, submissions, bots, rounds, [], [], [], []);
        var settings = new TournamentEventSettings("", now.AddDays(-1), Published: true);
        var requirements = TournamentCompetition.Requirements(new TournamentState(plan) { Event = settings });
        var maps = new List<TournamentMap>();
        int[] values = [10, 30, 100, 200, 500];
        void Map(string kind, string purpose, int leg)
        {
            var index = maps.Count;
            // Distinct, symmetric 6x6 layouts with a permanently empty start corner.
            var tiles = new int[36];
            foreach (int origin in new[] { 7, 14, 8 })
            {
                int x = origin % 6, y = origin / 6;
                int value = values[index % values.Length];
                index /= values.Length;
                foreach (int mx in new[] { x, 5 - x })
                    foreach (int my in new[] { y, 5 - y }) tiles[my * 6 + mx] = value;
            }
            var snapshot = new MapSnapshot { Id = "competition-" + Guid.NewGuid().ToString("N"), Revision = 1,
                Columns = 6, Rows = 6, Tiles = tiles, Settings = JsonSerializer.SerializeToElement(content.Defaults, Protocol.JsonOptions) };
            maps.Add(new(Guid.NewGuid(), rounds.Single(r => r.Kind == kind).Id, purpose, leg, snapshot, false, false, 2468));
        }
        foreach (var requirement in requirements)
        {
            for (int leg = 1; leg <= requirement.Regular; leg++)
                Map(requirement.Round, requirement.Round == "qualifier" ? "qualifier" : "regular", leg);
            for (int leg = 1; leg <= requirement.Tiebreak; leg++) Map(requirement.Round, "tiebreak", leg);
        }
        plan = plan with { Maps = maps.ToArray() };
        await store.CreateAsync(plan, eventSettings: settings);
        await store.ChangeAsync(plan.Id, state => TournamentEventTransitions.Close(state, now));
        return (await store.GetAsync(plan.Id))!;
    }
}
