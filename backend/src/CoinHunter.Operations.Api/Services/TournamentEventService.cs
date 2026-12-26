using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Operations.Api.Services;

public sealed record TournamentSettingsRequest(Guid Id, long ExpectedRevision, string Name, string Description,
    DateTimeOffset OpensAt, DateTimeOffset SubmissionDeadline, DateTimeOffset StartsAt, int? Capacity);
public sealed record TournamentMapAssignmentRequest(string Round, string Kind, int Leg, string MapId, int Revision,
    bool BlackMatter, bool DestroyWalls, uint Seed);
public sealed record TournamentSubmitRequest(Guid RequestId, Guid AlgorithmId, int Revision);
public sealed record TournamentTestRequest(Guid RequestId, Guid AlgorithmId, int Revision, string MapId, int MapRevision,
    int PlayerCount, int StartSlot, string CharacterId, bool BlackMatter, bool DestroyWalls, uint Seed);

public sealed class TournamentEventService(ITournamentStore store, TournamentCoordinator coordinator, AccountService accounts,
    AlgorithmValidationService validation, AlgorithmLanguages languages, GameContent content, ITournamentExecutionGateway execution)
{
    private static readonly string[] RoundKinds = ["qualifier", "round16", "quarterfinal", "semifinal", "final"];
    private readonly SemaphoreSlim[] submissionGates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1)).ToArray();
    private static Guid StableId(params string[] parts) => new(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('/', parts)))[..16]);
    private static void Require(bool condition, string message, int status = 400)
    { if (!condition) throw new ServiceFault(status, message); }

    public async Task<TournamentState> Get(Guid id, bool admin, CancellationToken token)
    {
        var state = await store.GetAsync(id, token);
        if (state?.Event is null || !admin && !state.Event.Published) throw new ServiceFault(404, "대회를 찾을 수 없습니다.");
        if (state.Event.ClosedAt is null && DateTimeOffset.UtcNow >= state.Plan.SubmissionDeadline &&
            (state.Event.Published || state.Plan.Submissions.Length > 0))
        {
            await store.ChangeAsync(id, s => TournamentEventTransitions.Close(s, DateTimeOffset.UtcNow), token);
            state = (await store.GetAsync(id, token))!;
            if (!admin && state.Event?.Published != true) throw new ServiceFault(404, "대회를 찾을 수 없습니다.");
        }
        return state;
    }

    public async Task<TournamentState[]> List(bool admin, CancellationToken token) =>
        (await store.ListAsync(token)).Where(s => s.Event is not null && (admin || s.Event.Published))
            .OrderByDescending(s => s.Plan.StartsAt).ToArray();

    public async Task<TournamentState> Create(Guid admin, TournamentSettingsRequest input, CancellationToken token)
    {
        Require(input.Id != Guid.Empty && !string.IsNullOrWhiteSpace(input.Name) && input.Name.Trim().Length <= 128, "대회 이름을 확인하세요.");
        var existing = await store.GetAsync(input.Id, token);
        if (existing is not null)
        {
            Require(existing.Plan.AdministratorId == admin && existing.Event is not null, "이미 사용된 대회 ID입니다.", 409);
            return existing;
        }
        var settings = new TournamentEventSettings(input.Description ?? "", input.OpensAt, input.Capacity);
        var rounds = RoundKinds.Select((kind, index) => new TournamentRound(StableId(input.Id.ToString(), kind), kind, index)).ToArray();
        var bots = new List<TournamentBot>();
        for (int i = 0; i < 3; i++)
        {
            var id = StableId(input.Id.ToString(), "bot", i.ToString());
            bots.Add(new(id, $"봇 {i + 1}", "javascript", await coordinator.FreezeBot(id, token)));
        }
        var plan = new TournamentPlan(input.Id, admin, input.Name.Trim(), input.SubmissionDeadline, input.StartsAt,
            [], [], bots.ToArray(), rounds, [], [], [], []);
        await store.CreateAsync(plan, token, settings);
        return await Get(input.Id, true, token);
    }

    public async Task SaveSettings(Guid id, TournamentSettingsRequest input, CancellationToken token)
    {
        await store.ChangeAsync(id, state =>
        {
            var old = TournamentEventTransitions.Event(state);
            TournamentEventTransitions.RequireDraftRevision(state, input.ExpectedRevision);
            Require(!string.IsNullOrWhiteSpace(input.Name) && input.Name.Trim().Length <= 128, "대회 이름을 확인하세요.");
            TournamentEventTransitions.Close(state, DateTimeOffset.UtcNow);
            old = TournamentEventTransitions.Event(state);
            Require(old.ClosedAt is null || (input.OpensAt == old.OpensAt && input.SubmissionDeadline == state.Plan.SubmissionDeadline &&
                input.Capacity == old.Capacity), "마감된 모집 조건은 변경할 수 없습니다.", 409);
            Require(input.Capacity is null || input.Capacity >= state.Plan.Entries.Length, "이미 신청한 인원보다 작은 정원은 설정할 수 없습니다.", 409);
            var plan = state.Plan with { Name = input.Name.Trim(), SubmissionDeadline = input.SubmissionDeadline, StartsAt = input.StartsAt };
            var settings = old with { Description = input.Description ?? "", OpensAt = input.OpensAt, Capacity = input.Capacity };
            TournamentEventTransitions.ValidateSettings(plan, settings);
            TournamentTransitions.Configure(state, plan, state.Revision);
            state.Event = settings;
            state.EventRevision++;
            return true;
        }, token);
    }

    public Task Publish(Guid id, bool published, long revision, CancellationToken token) => store.ChangeAsync(id, state =>
    {
        var settings = TournamentEventTransitions.Event(state);
        Require(state.EventRevision == revision, "대회 설정이 변경되었습니다. 다시 조회하세요.", 409);
        if (published && settings.ClosedAt is null) Require(DateTimeOffset.UtcNow < state.Plan.SubmissionDeadline, "모집 마감 시각을 확인하세요.");
        state.Event = settings with { Published = published };
        state.EventRevision++;
        return true;
    }, token);

    public static string Status(TournamentState state, DateTimeOffset now)
    {
        var settings = TournamentEventTransitions.Event(state);
        if (settings.ClosedAt.HasValue || now >= state.Plan.SubmissionDeadline)
        {
            if (state.Plan.Submissions.Length < 8) return "cancelled";
            if (state.Bracket is not null)
            {
                if (TournamentMainRounds.RequiresReview(state)) return "main-review";
                if (state.MainCompletedAt.HasValue) return "completed";
                return now >= state.Plan.StartsAt ? "main-running" : "bracket-confirmed";
            }
            if (TournamentCompetition.ReadyForBracket(state)) return "bracket-ready";
            return state.Plan.Submissions.Length > 64 && now >= state.Plan.StartsAt ? "qualifying" : "closed";
        }
        return now < settings.OpensAt ? "scheduled" : "recruiting";
    }

    public static object PublicSummary(TournamentState state) => new
    {
        id = state.Plan.Id, name = state.Plan.Name, description = state.Event!.Description, opensAt = state.Event.OpensAt,
        submissionDeadline = state.Plan.SubmissionDeadline, startsAt = state.Plan.StartsAt, capacity = state.Event.Capacity,
        participants = state.Plan.Submissions.Length, status = Status(state, DateTimeOffset.UtcNow)
    };

    public static object? MySubmission(TournamentState state, Guid user)
    {
        var entry = state.Plan.Entries.SingleOrDefault(e => e.UserId == user);
        var submission = entry is null ? null : state.Plan.Submissions.SingleOrDefault(s => s.EntryId == entry.Id);
        return submission is null ? null : SubmissionView(submission, state.ConfirmedEntries.ContainsKey(entry!.Id) ||
            DateTimeOffset.UtcNow >= state.Plan.SubmissionDeadline, true);
    }

    private static object SubmissionView(TournamentSubmission s, bool confirmed, bool current) => new
    {
        s.Id, s.AlgorithmId, s.Revision, s.Name, s.Language, s.SubmittedAt, s.SubmissionOrder, confirmed, current
    };

    public static object AdminDetail(TournamentState state) => new
    {
        summary = PublicSummary(state), revision = state.EventRevision, published = state.Event!.Published, state.Event.ClosedAt,
        maps = state.PrivateMaps.Select(MapSummary),
        assignments = state.Plan.Maps.Select(m => new { m.Id, round = state.Plan.Rounds.Single(r => r.Id == m.RoundId).Kind,
            m.Kind, m.Leg, mapId = m.Map.Id, revision = m.Map.Revision, m.BlackMatter, m.DestroyWalls, m.Seed }),
        participants = state.Plan.Entries.Select(e => new { e.Id, e.Nickname, submission = MySubmission(state, e.UserId) }),
        tests = state.Attempts.Where(a => a.Purpose == "test").Select(a => new { a.ExecutionId, a.State, a.Reason, a.ReservedAt,
            mapId = state.Execution(a).Map.Id, mapRevision = state.Execution(a).Map.Revision }),
        competition = CompetitionDetail(state)
    };

    private static object BracketView(TournamentState state, TournamentBracketLayout layout)
    {
        var groupNames = state.Plan.Groups.Concat(layout.Groups).DistinctBy(g => g.Id).ToDictionary(g => g.Id,
            g => new { round = state.Plan.Rounds.Single(r => r.Id == g.RoundId).Kind, g.Order });
        var entries = state.Plan.Entries.ToDictionary(e => e.Id);
        return layout.Groups.Select(g => new
        {
            g.Id, round = groupNames[g.Id].round, g.Order, g.AdvanceCount,
            slots = layout.Slots.Where(s => s.GroupId == g.Id).OrderBy(s => s.StartSlot).Select(s => new
            {
                s.StartSlot, entryId = state.EntryFor(s),
                nickname = state.EntryFor(s) is { } entry ? entries[entry].Nickname : null,
                bot = s.BotId is { } bot ? state.Plan.Bots.Single(b => b.Id == bot).Name : null,
                from = s.FromGroupId is { } group ? groupNames[group] : null,
                s.FromRank
            })
        });
    }

    private static object CompetitionDetail(TournamentState state)
    {
        var progress = TournamentCompetition.QualificationProgress(state);
        var entries = state.Plan.Entries.ToDictionary(e => e.Id);
        return new
        {
            expectedRevision = state.Revision,
            readyForBracket = TournamentCompetition.ReadyForBracket(state),
            settingsLocked = state.Bracket is not null || state.Attempts.Any(a => a.Purpose == "official"),
            requirements = TournamentCompetition.Requirements(state),
            qualification = new
            {
                progress.Total, progress.Waiting, progress.Active, progress.Completed, progress.NeedsReview,
                missingTiming = progress.MissingTiming.Select(id => new { entryId = id, nickname = entries[id].Nickname }),
                retryableEntries = progress.RetryableEntries.Select(id => new { entryId = id, nickname = entries[id].Nickname }),
                rankings = state.Qualification?.Rankings.Select(r => new { r.EntryId, nickname = entries[r.EntryId].Nickname,
                    r.Rank, r.Score, r.Selected, r.TimingNs, r.SubmissionOrder, r.Result, r.InitializationFailure })
            },
            confirmation = state.Bracket,
            reviewRequired = TournamentMainRounds.RequiresReview(state),
            qualificationReviewRequired = state.QualificationReviewRequired,
            qualificationConflicts = state.QualificationConflicts.Select(c => new
            {
                c.ExecutionId, c.AdoptedVersion, offeredVersion = c.Offered.ResultVersion,
                players = c.Offered.Players.Where(p => p.EntryId.HasValue).Select(p =>
                    new { nickname = entries[p.EntryId!.Value].Nickname, p.Score, timingNs = p.Timing?.TotalNs })
            }),
            reviewResolutions = state.ReviewResolutions.Select(r => new { r.RequestId, r.AdministratorId, r.Action, r.Reason, r.At }),
            qualificationRecovery = QualificationRecoveryView(state),
            groups = state.Bracket is null ? null : BracketView(state, TournamentCompetition.ConfirmedLayout(state)),
            main = MainDetail(state, entries)
        };
    }

    private static object QualificationRecoveryView(TournamentState state)
    {
        var main = state.Plan.Fixtures.Where(f => f.Kind != "qualifier").Select(f => f.Id).ToHashSet();
        var attempts = state.Attempts.Where(a => a.Purpose == "official" && main.Contains(a.FixtureId)).ToArray();
        bool eligible = state.QualificationReviewRequired && state.QualificationConflicts.Count > 0 &&
            state.MainResultConflicts.Count == 0 && attempts.All(a => a.Result is null) && state.Decisions.Count == 0;
        var corrections = state.QualificationConflicts.GroupBy(c => c.ExecutionId)
            .ToDictionary(g => g.Key, g => g.MaxBy(c => c.Offered.ResultVersion)!.Offered);
        var proposed = corrections.Count > 0 ? TournamentCompetition.QualificationProgress(state, corrections).Selection : null;
        var previous = state.Qualification?.Rankings.Where(r => r.Selected).Select(r => r.EntryId).ToHashSet() ?? [];
        var selected = proposed?.Rankings.Where(r => r.Selected).Select(r => r.EntryId).ToHashSet() ?? [];
        var entries = state.Plan.Entries.ToDictionary(e => e.Id, e => e.Nickname);
        return new { canFence = eligible && proposed is not null && attempts.Any(a => !a.CleanupConfirmed && a.State != "cancelling"),
            canRebuild = eligible && proposed is not null && attempts.All(a => a.CleanupConfirmed && a.FinalizationComplete),
            added = proposed is null ? [] : selected.Except(previous).Select(id => entries[id]).ToArray(),
            removed = proposed is null ? [] : previous.Except(selected).Select(id => entries[id]).ToArray() };
    }

    private static object MainDetail(TournamentState state, Dictionary<Guid, TournamentEntry> entries)
    {
        var bots = state.Plan.Bots.ToDictionary(b => b.Id);
        return new
        {
            state.MainCompletedAt,
            conflicts = state.MainResultConflicts,
            groups = TournamentMainRounds.Progress(state, DateTimeOffset.UtcNow).Select(group => new
            {
                group.GroupId, group.Round, group.Order, group.AdvanceCount, group.State, group.RegularCompleted, group.RegularTotal,
                group.MissingTiming,
                rankings = group.Rankings.Select(r => new { r.EntryId, nickname = entries[r.EntryId].Nickname, r.Rank, r.Score,
                    r.TiebreakScore, r.TimingNs, r.SubmissionOrder, r.TiebreakResult }),
                decision = group.Decision is { } d ? new { d.Basis, d.Results, d.DecidedAt } : null,
                fixtures = group.Fixtures.Select(f => new { f.FixtureId, f.Kind, f.Leg, f.ExecutionId, f.State, f.Reason, f.Attempts,
                    f.CanRetry, players = f.Players?.Select(p => new { name = p.EntryId is { } entry ? entries[entry].Nickname : bots[p.BotId!.Value].Name,
                        p.Score, bot = p.BotId.HasValue, p.InitializationFailure }) })
            })
        };
    }

    public static object PublicCompetition(TournamentState state, Guid userId)
    {
        var progress = TournamentCompetition.QualificationProgress(state);
        var entry = state.Plan.Entries.SingleOrDefault(e => e.UserId == userId);
        var rank = entry is null ? null : state.Qualification?.Rankings.SingleOrDefault(r => r.EntryId == entry.Id);
        var mainGroups = state.Plan.Groups.Where(g => state.Plan.Rounds.Single(r => r.Id == g.RoundId).Kind != "qualifier").ToArray();
        var final = mainGroups.SingleOrDefault(g => state.Plan.Rounds.Single(r => r.Id == g.RoundId).Kind == "final");
        var winner = final is null ? null : state.Decisions.SingleOrDefault(d => d.GroupId == final.Id)?.Rankings.SingleOrDefault(r => r.Rank == 1);
        return new
        {
            qualification = new { progress.Total, progress.Waiting, progress.Active, progress.Completed, progress.NeedsReview,
                selectionReady = state.Qualification is not null,
                reviewRequired = state.QualificationReviewRequired,
                mine = rank is null ? null : new { rank.Rank, rank.Score, rank.Selected, rank.TimingNs, rank.SubmissionOrder,
                    initializationFailed = rank.InitializationFailure is not null } },
            bracketConfirmed = state.Bracket is not null,
            main = new
            {
                totalGroups = mainGroups.Length,
                confirmedGroups = state.Decisions.Count(d => mainGroups.Any(g => g.Id == d.GroupId)),
                completedAt = state.MainCompletedAt,
                reviewRequired = TournamentMainRounds.RequiresReview(state),
                winner = winner is null ? null : new { nickname = state.Plan.Entries.Single(e => e.Id == winner.EntryId).Nickname, winner.Score }
            }
        };
    }

    public async Task<object> PreviewBracket(Guid id, uint seed, CancellationToken token)
    {
        var state = await Get(id, true, token);
        Require(state.Bracket is null, "이미 본선 대진이 확정되었습니다.", 409);
        var layout = TournamentCompetition.BuildBracket(state, seed);
        return new { seed, expectedRevision = state.Revision, requirements = TournamentCompetition.Requirements(state), groups = BracketView(state, layout) };
    }

    public async Task<object> ConfirmBracket(Guid id, long expectedRevision, uint seed, CancellationToken token)
    {
        await Get(id, true, token);
        await store.ChangeAsync(id, state =>
        {
            TournamentCompetition.ConfirmBracket(state, expectedRevision, seed, DateTimeOffset.UtcNow);
            return true;
        }, token);
        return AdminDetail(await Get(id, true, token));
    }

    public async Task<Guid> RetryQualifier(Guid id, Guid entryId, Guid requestId, Guid administratorId, CancellationToken token)
    {
        Require(entryId != Guid.Empty && requestId != Guid.Empty, "예선 재실행 요청을 확인하세요.");
        await Get(id, true, token);
        return await store.ChangeAsync(id, state =>
        {
            var before = state.Attempts.ToArray();
            var now = DateTimeOffset.UtcNow;
            var retry = TournamentCompetition.RetryQualification(state, entryId, StableId(id.ToString(), "qualifier-retry", requestId.ToString()), now);
            if (before.All(a => a.ExecutionId != retry.ExecutionId))
                TournamentTransitions.RecordReplacement(state, before.Single(a => a.Purpose == "official" && a.FixtureId == retry.FixtureId && a.Number == retry.Number - 1), retry, now, administratorId);
            return retry.ExecutionId;
        }, token);
    }

    public async Task<Guid> RetryMain(Guid id, Guid executionId, Guid requestId, Guid administratorId, CancellationToken token)
    {
        Require(executionId != Guid.Empty && requestId != Guid.Empty, "본선 재실행 요청을 확인하세요.");
        await Get(id, true, token);
        return await store.ChangeAsync(id, state =>
        {
            var previous = TournamentTransitions.Attempt(state, executionId);
            var now = DateTimeOffset.UtcNow;
            var key = StableId(id.ToString(), "main-retry", requestId.ToString());
            bool repeated = state.Attempts.Any(a => a.RequestId == key);
            var retry = TournamentMainRounds.Retry(state, executionId, key, now);
            if (!repeated) TournamentTransitions.RecordReplacement(state, previous, retry, now, administratorId);
            return retry.ExecutionId;
        }, token);
    }

    private sealed record OperationHistory(Guid ExecutionId, string Kind, string? Reason, DateTimeOffset At,
        Guid? PreviousExecutionId = null, Guid? AdministratorId = null, int? ResultVersion = null);

    public async Task RecheckTermination(Guid id, Guid executionId, Guid requestId, Guid administratorId, CancellationToken token)
    {
        Require(executionId != Guid.Empty && requestId != Guid.Empty, "종료 확인 요청을 확인하세요.");
        await Get(id, true, token);
        await store.ChangeAsync(id, state =>
        {
            TournamentTransitions.RecheckTermination(state, executionId, requestId, administratorId, DateTimeOffset.UtcNow);
            return true;
        }, token);
    }

    public async Task ResolveReview(Guid id, Guid requestId, Guid administrator, long expectedRevision, string action, string reason,
        CancellationToken token)
    {
        await Get(id, true, token);
        await coordinator.ChangeStartControl(id, state =>
        {
            TournamentCompetition.ResolveReview(state, requestId, administrator, expectedRevision, action, reason?.Trim() ?? "", DateTimeOffset.UtcNow);
            return true;
        }, token);
    }

    public async Task<object> Operations(Guid id, string section, string filter, int page, CancellationToken token)
    {
        const int pageSize = 10;
        Require(section is "attempts" or "history" && filter is "all" or "active" or "review" or "finished" &&
            page >= 1 && page <= int.MaxValue / pageSize, "운영 기록 조회 조건을 확인하세요.");
        var state = await Get(id, true, token);
        var attempts = state.Attempts.Where(a => a.Purpose == "official").ToArray();
        var fixtures = state.Plan.Fixtures.ToDictionary(f => f.Id);
        var groups = state.Plan.Groups.ToDictionary(g => g.Id);
        var rounds = state.Plan.Rounds.ToDictionary(r => r.Id);
        var entries = state.Plan.Entries.ToDictionary(e => e.Id);
        var submissions = state.Plan.Submissions.ToDictionary(s => s.Id);
        var byExecution = attempts.ToDictionary(a => a.ExecutionId);
        var conflicts = state.MainResultConflicts.Select(c => c.ExecutionId)
            .Concat(state.QualificationConflicts.Select(c => c.ExecutionId)).ToHashSet();
        bool Active(TournamentAttempt a) => a.State is "reserved" or "prepared" or "running" or "awaiting-records" or "cancelling";
        bool Review(TournamentAttempt a) => a.State == "needs-review" || conflicts.Contains(a.ExecutionId);
        bool TimingMissing(TournamentAttempt a) => a.State == "accepted" && a.Reason == "timing-incomplete";
        object Describe(TournamentAttempt a)
        {
            var fixture = fixtures[a.FixtureId];
            var group = groups[fixture.GroupId];
            return new { a.ExecutionId, fixtureId = fixture.Id, round = rounds[group.RoundId].Kind, group.Order, fixture.Kind, fixture.Leg,
                entrant = fixture.Kind == "qualifier" ? a.Participants.Select(p => p.Tournament?.SubmissionId)
                    .Where(s => s.HasValue).Select(s => entries[submissions[s!.Value].EntryId].Nickname).FirstOrDefault() : null,
                a.Number, a.State, a.Reason, a.ReviewReason, a.ReservedAt, a.RetryAfter, a.ConnectionRetryPending,
                a.CleanupConfirmed, a.FinalizationComplete, canRecheck = a.State == "needs-review" && !a.CleanupConfirmed && a.Result is null,
                resultVersion = a.Result?.ResultVersion, adoptedAt = a.Result?.AdoptedAt,
                timingMissing = a.Result?.Players.Count(p => p.EntryId.HasValue && p.InitializationFailure is null && p.Timing?.TotalNs is null),
                initializationFailures = a.Result?.Players.Where(p => p.EntryId.HasValue && p.InitializationFailure is not null)
                    .Select(p => new { nickname = entries[p.EntryId!.Value].Nickname, reason = p.InitializationFailure }) };
        }
        var last = attempts.Where(a => a.State == "accepted" && a.Result is not null).MaxBy(a => a.Result!.AdoptedAt);
        var summary = new { queued = attempts.Count(a => a.State == "reserved"), resourceWaiting = attempts.Count(a => a.State == "reserved" && a.Reason == "resource-waiting"),
            prepared = attempts.Count(a => a.State == "prepared"),
            running = attempts.Count(a => a.State == "running"), recording = attempts.Count(a => a.State == "awaiting-records"),
            fencing = attempts.Count(a => a.State == "cancelling"), reconnecting = attempts.Count(a => a.ConnectionRetryPending),
            review = attempts.Count(Review), timingMissing = attempts.Count(TimingMissing), finalized = attempts.Count(a => a.State == "accepted"),
            cleanupPending = attempts.Count(a => a.CleanupConfirmed && !a.FinalizationComplete), lastCompleted = last is null ? null : Describe(last) };
        if (section == "attempts")
        {
            var rows = attempts.Where(a => filter switch { "active" => Active(a), "review" => Review(a) || TimingMissing(a) || a.ConnectionRetryPending, "finished" => !Active(a), _ => true })
                .OrderBy(a => Active(a) ? 0 : Review(a) ? 1 : 2).ThenByDescending(a => a.ReservedAt).ThenBy(a => a.ExecutionId).ToArray();
            return new { summary, page, pageSize, total = rows.Length, items = rows.Skip((page - 1) * pageSize).Take(pageSize).Select(Describe) };
        }
        var history = state.RecoveryEvents.Where(e => byExecution.ContainsKey(e.ExecutionId))
            .Select(e => new OperationHistory(e.ExecutionId, e.Kind, e.Reason, e.At, e.PreviousExecutionId, e.AdministratorId)).ToList();
        var replacements = history.Where(e => e.Kind == "replacement").Select(e => e.ExecutionId).ToHashSet();
        var byNumber = attempts.ToDictionary(a => (a.FixtureId, a.Number));
        foreach (var attempt in attempts)
        {
            if (attempt.Number > 1 && !replacements.Contains(attempt.ExecutionId))
            {
                var previous = byNumber.GetValueOrDefault((attempt.FixtureId, attempt.Number - 1));
                history.Add(new(attempt.ExecutionId, "replacement", previous?.Reason, attempt.ReservedAt, previous?.ExecutionId));
            }
            foreach (var result in (attempt.EarlierResults ?? []).Concat(attempt.Result is { } current ? [current] : []))
                history.Add(new(attempt.ExecutionId, "result-adopted", result.TimingVerified ? null : "timing-incomplete", result.AdoptedAt, ResultVersion: result.ResultVersion));
        }
        history.AddRange(state.MainResultConflicts.Select(c => new OperationHistory(c.ExecutionId, "result-conflict", c.Reason,
            c.DetectedAt, ResultVersion: c.OfferedVersion)));
        history.AddRange(state.Notices.Where(n => n.ReceivedAt.HasValue && byExecution.ContainsKey(n.ExecutionId) && n.Disposition != "accepted")
            .Select(n => new OperationHistory(n.ExecutionId, "result-notice", n.Disposition, n.ReceivedAt!.Value, ResultVersion: n.ResultVersion)));
        var ordered = history.OrderByDescending(e => e.At).ThenBy(e => e.ExecutionId).ThenBy(e => e.Kind, StringComparer.Ordinal).ToArray();
        return new { summary, page, pageSize, total = ordered.Length, items = ordered.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(e => new { e.Kind, e.Reason, e.At, e.PreviousExecutionId, e.AdministratorId, e.ResultVersion,
                attempt = byExecution.TryGetValue(e.ExecutionId, out var attempt) ? Describe(attempt) : null }) };
    }

    private static object MapSummary(JsonObject map) => new
    {
        id = map.Text("id"), name = map.Text("name"), description = map.Text("description"), columns = map.Int("columns"), rows = map.Int("rows"),
        draftRevision = map.Int("revision"), publishedRevision = (int?)null, enabled = false, source = "custom"
    };

    private static JsonObject PrivateMap(TournamentState state, string mapId) => state.PrivateMaps.SingleOrDefault(m => m.Text("id") == mapId)
        ?? throw new ServiceFault(404, "대회 전용 맵을 찾을 수 없습니다.");

    public async Task<object> Maps(Guid id, CancellationToken token) => new { maps = (await Get(id, true, token)).PrivateMaps.Select(MapSummary) };
    public async Task<object> Map(Guid id, string mapId, CancellationToken token)
    {
        var map = PrivateMap(await Get(id, true, token), mapId);
        return new { map, state = MapSummary(map) };
    }

    private static void RequireMapEditing(TournamentState state)
    {
        TournamentEventTransitions.Event(state);
        Require(state.Bracket is null && !state.Attempts.Any(a => a.Purpose == "official"), "대진 확정 또는 공식 경기 시작 후 전용 맵을 편집할 수 없습니다.", 409);
    }

    public Task<object> SaveMap(Guid id, string? mapId, JsonObject input, CancellationToken token) => store.ChangeAsync<object>(id, state =>
    {
        RequireMapEditing(state);
        var previous = mapId is null ? null : PrivateMap(state, mapId);
        Require(previous is null || input.Int("expectedRevision", -1) == previous.Int("revision"), "맵 버전이 변경되었습니다.", 409);
        var map = new JsonObject { ["schemaVersion"] = 1, ["id"] = mapId ?? "event-map-" + Guid.NewGuid().ToString("N"),
            ["revision"] = (previous?.Int("revision") ?? 0) + 1, ["name"] = input.Text("name").Trim(), ["description"] = input.Text("description"),
            ["columns"] = input.Int("columns"), ["rows"] = input.Int("rows"), ["tiles"] = input["tiles"]?.DeepClone(),
            ["settings"] = input["settings"]?.DeepClone() ?? previous?["settings"]?.DeepClone() ?? content.Defaults };
        MapRules.Validate(map, content, false);
        if (previous is not null) state.PrivateMaps.Remove(previous);
        state.PrivateMaps.Add(map);
        state.EventRevision++;
        return new { map, state = MapSummary(map) };
    }, token);

    public Task<object> RenameMap(Guid id, string mapId, JsonObject input, CancellationToken token) => store.ChangeAsync<object>(id, state =>
    {
        RequireMapEditing(state);
        var map = PrivateMap(state, mapId);
        var revision = map.Int("revision");
        Require(input.Int("expectedRevision", -1) == revision, "맵 버전이 변경되었습니다. 대회 관리 화면을 새로고침해 주세요.", 409);
        var name = input.Text("name").Trim();
        var previousEventRevision = state.EventRevision;
        if (name != map.Text("name"))
        {
            map["name"] = name;
            map["revision"] = revision + 1;
            MapRules.Validate(map, content, false);
            state.EventRevision++;
        }
        return new { map = MapSummary(map), previousEventRevision, revision = state.EventRevision };
    }, token);

    private MapSnapshot Snapshot(JsonObject map)
    {
        MapRules.Validate(map, content, true);
        return new() { Id = map.Text("id"), Revision = map.Int("revision"), Columns = map.Int("columns"), Rows = map.Int("rows"),
            Tiles = map["tiles"]!.AsArray().Select(tile => tile!.GetValue<int>()).ToArray(), Settings = JsonSerializer.SerializeToElement(map["settings"], Protocol.JsonOptions) };
    }

    public Task SaveSchedule(Guid id, long revision, TournamentMapAssignmentRequest[] assignments, CancellationToken token) => store.ChangeAsync(id, state =>
    {
        TournamentEventTransitions.Event(state);
        TournamentEventTransitions.RequireDraftRevision(state, revision);
        var maps = assignments.Select(a =>
        {
            var round = state.Plan.Rounds.SingleOrDefault(r => r.Kind == a.Round) ?? throw new ServiceFault(400, "라운드를 확인하세요.");
            int legs = round.Kind == "quarterfinal" ? 2 : round.Kind is "semifinal" or "final" ? 3 : 1;
            Require(a.Leg > 0 && (round.Kind == "qualifier" ? a.Kind == "qualifier" && a.Leg == 1 :
                a.Kind == "regular" && a.Leg <= legs || a.Kind == "tiebreak"), "차전 번호를 확인하세요.");
            var map = PrivateMap(state, a.MapId);
            var retained = state.Plan.Maps.SingleOrDefault(m => m.RoundId == round.Id && m.Kind == a.Kind && m.Leg == a.Leg &&
                m.Map.Id == a.MapId && m.Map.Revision == a.Revision);
            Require(map.Int("revision") == a.Revision || retained is not null, "대회 맵 버전이 변경되었습니다.", 409);
            return new TournamentMap(StableId(id.ToString(), a.Round, a.Kind, a.Leg.ToString()), round.Id, a.Kind, a.Leg,
                retained?.Map ?? Snapshot(map), a.BlackMatter, a.DestroyWalls, a.Seed);
        }).ToArray();
        Require(maps.Select(m => m.Map.Id).Distinct().Count() == maps.Length, "한 전용 맵은 한 차전 또는 결정전 풀에만 배정할 수 있습니다.");
        TournamentTransitions.Configure(state, state.Plan with { Maps = maps }, state.Revision);
        state.EventRevision++;
        return true;
    }, token);

    private async Task<(JsonObject Algorithm, SourceReference Source, string Language)> ReadApproved(Guid user, Guid algorithm, int revision)
    {
        var code = await accounts.Algorithm(user.ToString(), algorithm.ToString());
        var language = code.Text("language", "javascript"); languages.Require(language, true);
        var check = code["validation"] as JsonObject;
        Require(code.Int("revision") == revision && revision > 0, "선택한 코드 버전이 변경되었습니다.", 409);
        Require(check is not null && check.Text("state") is "passed" or "warning" && check.Text("version") == validation.VersionFor(language) &&
            check.Text("sourceHash") == code.Text("sourceHash") && (language != "csharp" || check.Bool("executionAllowed")),
            "현재 버전의 코드 검사를 먼저 통과하세요.", 409);
        var source = await accounts.Sources.Describe(Guid.Parse(code.Text("sourceKey")), language);
        Require(source.Sha256 == code.Text("sourceHash"), "저장된 코드의 무결성을 확인할 수 없습니다.", 409);
        return (code, source, language);
    }

    public async Task<object> Submit(Guid id, Guid user, string nickname, TournamentSubmitRequest input, CancellationToken token)
    {
        Require(input.RequestId != Guid.Empty && input.AlgorithmId != Guid.Empty && input.Revision > 0, "제출 요청을 확인하세요.");
        var gate = submissionGates[(uint)HashCode.Combine(id, user) % (uint)submissionGates.Length];
        await gate.WaitAsync(token);
        try { return await SubmitLocked(id, user, nickname, input, token); }
        finally { gate.Release(); }
    }

    private async Task<object> SubmitLocked(Guid id, Guid user, string nickname, TournamentSubmitRequest input, CancellationToken token)
    {
        await Get(id, false, token);
        var (previousState, previous) = await store.ChangeSubmissionAsync(id, user, input.RequestId, (state, receipt) =>
        {
            if (state.Event?.Published != true) throw new ServiceFault(404, "대회를 찾을 수 없습니다.");
            return TournamentEventTransitions.ReuseSubmission(state, user, input.RequestId,
                input.AlgorithmId.ToString(), input.Revision, DateTimeOffset.UtcNow, receipt);
        }, token);
        if (previous is not null) return ReceiptView(previousState, previous);
        var (code, source, language) = await ReadApproved(user, input.AlgorithmId, input.Revision);
        var submissionId = StableId(id.ToString(), user.ToString(), input.RequestId.ToString(), "submission");
        var version = await store.FindSubmissionVersionAsync(id, user, input.AlgorithmId.ToString(), input.Revision, language, source.Sha256, token);
        var sourceId = version?.Source.SourceKey ??
            StableId(id.ToString(), user.ToString(), input.AlgorithmId.ToString(),
            input.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture), language, source.Sha256, "submission-source");
        var pinned = await coordinator.FreezeSource(sourceId, source, language, token);
        var (submittedState, submitted) = await store.ChangeSubmissionAsync(id, user, input.RequestId, (state, receipt) =>
        {
            if (state.Event?.Published != true) throw new ServiceFault(404, "대회를 찾을 수 없습니다.");
            return TournamentEventTransitions.Submit(state, user, nickname, input.RequestId, submissionId,
                input.AlgorithmId.ToString(), input.Revision, code.Text("name"), language, pinned, DateTimeOffset.UtcNow, receipt);
        }, token);
        return ReceiptView(submittedState, submitted!);
    }

    private static object ReceiptView(TournamentState state, TournamentSubmissionReceipt receipt)
    {
        bool current = state.Plan.Submissions.Any(s => s.Id == receipt.Submission.Id);
        return SubmissionView(receipt.Submission, current && state.ConfirmedEntries.ContainsKey(receipt.Submission.EntryId), current);
    }

    public Task<object?> Confirm(Guid id, Guid user, Guid submissionId, CancellationToken token) => store.ChangeAsync(id, state =>
    {
        if (state.Event?.Published != true) throw new ServiceFault(404, "대회를 찾을 수 없습니다.");
        TournamentEventTransitions.Confirm(state, user, submissionId, DateTimeOffset.UtcNow);
        return MySubmission(state, user);
    }, token);

    public async Task<TournamentBanner?> Banner(bool admin, CancellationToken token)
    {
        var banner = await store.GetBannerAsync(token);
        if (banner is null || admin) return banner;
        return (await store.GetAsync(banner.TournamentId, token))?.Event?.Published == true ? banner : null;
    }

    public Task SetBanner(TournamentBanner? banner, CancellationToken token)
    {
        if (banner is not null)
        {
            Require(!string.IsNullOrWhiteSpace(banner.Title) && banner.Title.Length <= 128, "배너 제목을 확인하세요.");
            if (!string.IsNullOrEmpty(banner.ImageData))
            {
                var separator = banner.ImageData.IndexOf(',');
                Require(separator > 0 && banner.ImageData.Length <= 2 * 1024 * 1024, "배너 이미지 크기 또는 형식을 확인하세요.");
                var type = banner.ImageData[..separator];
                byte[] bytes;
                try { bytes = Convert.FromBase64String(banner.ImageData[(separator + 1)..]); }
                catch (FormatException) { throw new ServiceFault(400, "배너 이미지 형식을 확인하세요."); }
                Require(type switch { "data:image/png;base64" => bytes.AsSpan().StartsWith(new byte[] {137,80,78,71,13,10,26,10}),
                    "data:image/jpeg;base64" => bytes.AsSpan().StartsWith(new byte[] {255,216,255}),
                    "data:image/webp;base64" => bytes.Length >= 12 && bytes.AsSpan(0,4).SequenceEqual("RIFF"u8) && bytes.AsSpan(8,4).SequenceEqual("WEBP"u8),
                    _ => false }, "PNG, JPEG 또는 WebP 배너 이미지를 선택하세요.");
            }
        }
        return store.SetBannerAsync(banner, token);
    }

    public async Task<Guid> StartTest(Guid id, Guid admin, TournamentTestRequest input, CancellationToken token)
    {
        Require(input.RequestId != Guid.Empty && input.PlayerCount is 2 or 4 && input.StartSlot is >= 0 and <= 3 &&
            input.CharacterId is "pengko" or "nyangtami" or "dino" or "lumi", "시험 경기 설정을 확인하세요.");
        var requestId = StableId(id.ToString(), admin.ToString(), "test", input.RequestId.ToString());
        var initial = await Get(id, true, token);
        if (initial.Attempts.SingleOrDefault(a => a.RequestId == requestId) is { } previous) return CheckTestRetry(previous, input);
        var (_, source, language) = await ReadApproved(admin, input.AlgorithmId, input.Revision);
        var pinned = await coordinator.FreezeSource(StableId(requestId.ToString(), "source"), source, language, token);
        return await store.ChangeAsync(id, state =>
        {
            if (state.Attempts.SingleOrDefault(a => a.RequestId == requestId) is { } found) return CheckTestRetry(found, input);
            var map = PrivateMap(state, input.MapId);
            var assigned = state.Plan.Maps.SingleOrDefault(m => m.Map.Id == input.MapId && m.Map.Revision == input.MapRevision);
            Require(map.Int("revision") == input.MapRevision || assigned is not null, "시험할 맵 버전이 변경되었습니다.", 409);
            var sources = new[] { pinned }.Concat(state.Plan.Bots.Take(input.PlayerCount - 1).Select(b => b.Source)).ToArray();
            var slots = new[] { input.StartSlot }.Concat(Enumerable.Range(0, 4).Where(s => s != input.StartSlot)).ToArray();
            var participants = sources.Select((s, index) => new ParticipantRequest
            {
                PlayerId = index, RunId = Guid.NewGuid(), Language = index == 0 ? language : state.Plan.Bots[index - 1].Language,
                Source = s with { SourceKey = Guid.NewGuid() }, StartSlot = slots[index], CharacterId = index == 0 ? input.CharacterId : "kobi",
                Tournament = new(Guid.NewGuid(), index == 0 ? pinned.SourceKey : null, index == 0 ? null : state.Plan.Bots[index - 1].Id)
            }).ToArray();
            var executionId = Guid.NewGuid();
            var request = new ExecutionRequest { ContractVersion = Protocol.Version, RequestId = requestId, MatchId = executionId,
                Scope = new() { Kind = "user", SubjectId = admin }, Map = assigned?.Map ?? Snapshot(map), Participants = participants,
                Options = new() { Mode = "tournament", BlackMatter = input.BlackMatter, DestroyWalls = input.DestroyWalls },
                Tournament = new(id, requestId, 1, "test", input.Seed) };
            ContractValidation.Execution(request, allowCSharpCandidate: true);
            state.Attempts.Add(new(executionId, requestId, requestId, 1, "test", participants, "reserved", DateTimeOffset.UtcNow,
                TestInputs: new(request, sources, input.AlgorithmId, input.Revision)));
            return executionId;
        }, token);
    }

    private static Guid CheckTestRetry(TournamentAttempt attempt, TournamentTestRequest input)
    {
        var frozen = attempt.TestInputs;
        Require(frozen is not null && frozen.AlgorithmId == input.AlgorithmId && frozen.AlgorithmRevision == input.Revision &&
            frozen.Request.Map.Id == input.MapId && frozen.Request.Map.Revision == input.MapRevision && frozen.Request.Participants.Length == input.PlayerCount &&
            frozen.Request.Participants[0].StartSlot == input.StartSlot && frozen.Request.Participants[0].CharacterId == input.CharacterId &&
            frozen.Request.Options.BlackMatter == input.BlackMatter && frozen.Request.Options.DestroyWalls == input.DestroyWalls &&
            frozen.Request.Tournament?.Seed == input.Seed, "시험 경기 요청 ID가 충돌합니다.", 409);
        return attempt.ExecutionId;
    }

    public async Task<TournamentAttempt> RequireTest(Guid id, Guid executionId, CancellationToken token) =>
        (await Get(id, true, token)).Attempts.SingleOrDefault(a => a.ExecutionId == executionId && a.Purpose == "test")
            ?? throw new ServiceFault(404, "시험 경기를 찾을 수 없습니다.");

    public async Task CancelTest(Guid id, Guid executionId, Guid administrator, CancellationToken token)
    {
        await Get(id, true, token);
        await coordinator.ChangeStartControl(id, state =>
        {
            TournamentTransitions.CancelTest(state, executionId, administrator, DateTimeOffset.UtcNow);
            return true;
        }, token);
    }

    public async Task<object> TestStatus(Guid id, Guid executionId, CancellationToken token)
    {
        var attempt = await RequireTest(id, executionId, token);
        JsonObject? view = null;
        try { view = await execution.View(executionId, token); }
        catch (ServiceFault f) when (f.Code == Protocol.ExecutionRecoveryQuarantinedCode) { }
        var record = await execution.Record(executionId, token);
        return new { attempt.State, attempt.Reason, engineState = view?.Text("state"), snapshot = view?["snapshot"], result = record?.Result?.Result,
            canCancel = !attempt.CleanupConfirmed && attempt.State is "reserved" or "prepared" or "running" or "awaiting-records" or "needs-review" };
    }
}
