using System.Text.Json;
using CoinHunter.Contracts;
using Microsoft.Extensions.Logging;

namespace CoinHunter.Infrastructure.Storage;

public sealed record TournamentEntry(Guid Id, Guid UserId, string Nickname);
public sealed record TournamentSubmission(Guid Id, Guid EntryId, string AlgorithmId, int Revision, string Name,
    string Language, SourceReference Source, DateTimeOffset SubmittedAt, long SubmissionOrder);
public sealed record TournamentBot(Guid Id, string Name, string Language, SourceReference Source);
public sealed record TournamentRound(Guid Id, string Kind, int Order);
public sealed record TournamentGroup(Guid Id, Guid RoundId, int Order, int AdvanceCount);
public sealed record TournamentSlot(Guid Id, Guid GroupId, int StartSlot, string CharacterId,
    Guid? EntryId = null, Guid? BotId = null, Guid? FromGroupId = null, int? FromRank = null);
public sealed record TournamentMap(Guid Id, Guid RoundId, string Kind, int Leg, MapSnapshot Map,
    bool BlackMatter, bool DestroyWalls, uint Seed);
public sealed record TournamentFixture(Guid Id, Guid GroupId, Guid MapId, string Kind, int Leg, Guid[] SlotIds);
public sealed record TournamentPlan(Guid Id, Guid AdministratorId, string Name, DateTimeOffset SubmissionDeadline,
    DateTimeOffset StartsAt, TournamentEntry[] Entries, TournamentSubmission[] Submissions, TournamentBot[] Bots,
    TournamentRound[] Rounds, TournamentGroup[] Groups, TournamentSlot[] Slots, TournamentMap[] Maps, TournamentFixture[] Fixtures);

// The immutable result contains participant identities, points and exact
// integer timing observations; the full event stream stays in the game DB.
public sealed record TournamentPlayerResult(int PlayerId, Guid SlotId, Guid? EntryId, Guid? BotId, int Score,
    ParticipantOfficialTiming? Timing, string? InitializationFailure = null);
public sealed record TournamentOfficialResult(Guid ExecutionId, int ResultVersion, Guid? NotificationId,
    bool TimingVerified, TournamentPlayerResult[] Players, DateTimeOffset AdoptedAt);
public sealed record TournamentRank(Guid EntryId, int Rank, long Score, int? TiebreakScore = null,
    long? TimingNs = null, long? SubmissionOrder = null, TournamentResultReference? TiebreakResult = null);
public sealed record TournamentResultReference(Guid ExecutionId, int Version);
public sealed record TournamentDecision(Guid GroupId, string Basis, TournamentRank[] Rankings,
    TournamentResultReference[] Results, DateTimeOffset DecidedAt);
public sealed record TournamentNotice(Guid Id, Guid ExecutionId, int ResultVersion, string Disposition, DateTimeOffset? ReceivedAt = null);
public sealed record TournamentMainResultConflict(Guid GroupId, Guid ExecutionId, int AdoptedVersion,
    int OfferedVersion, string Reason, DateTimeOffset DetectedAt, TournamentOfficialResult? Offered = null);
public sealed record TournamentQualificationConflict(Guid ExecutionId, int AdoptedVersion, TournamentOfficialResult Offered);
public sealed record TournamentReviewResolution(Guid RequestId, Guid AdministratorId, string Action, string Reason, DateTimeOffset At,
    bool QualificationReviewRequired, TournamentQualificationConflict[] QualificationConflicts,
    TournamentMainResultConflict[] MainConflicts);
public sealed record TournamentRecoveryEvent(Guid ExecutionId, string Kind, string? Reason, DateTimeOffset At,
    Guid? PreviousExecutionId = null, Guid? AdministratorId = null, Guid? RequestId = null);
public sealed record TournamentTestInputs(ExecutionRequest Request, SourceReference[] Sources, Guid? AlgorithmId = null, int? AlgorithmRevision = null);
public sealed record TournamentEventSettings(string Description, DateTimeOffset OpensAt, int? Capacity = null,
    bool Published = false, DateTimeOffset? ClosedAt = null);
public sealed record TournamentSubmissionReceipt(Guid RequestId, Guid UserId, TournamentSubmission Submission);
public sealed record TournamentBanner(Guid TournamentId, string Title, string? ImageData);
public sealed record TournamentAttempt(Guid ExecutionId, Guid RequestId, Guid FixtureId, int Number, string Purpose,
    ParticipantRequest[] Participants, string State, DateTimeOffset ReservedAt,
    string? Reason = null, DateTimeOffset? RetryAfter = null, TournamentOfficialResult? Result = null,
    bool CleanupConfirmed = false, TournamentOfficialResult[]? EarlierResults = null, int RecoveryRetries = 0,
    TournamentTestInputs? TestInputs = null, bool FinalizationComplete = false, string? ReviewReason = null,
    bool ConnectionRetryPending = false);
public sealed record TournamentExecutionIndex(Guid TournamentId, Guid FixtureId, Guid ExecutionId, string State,
    DateTimeOffset? RetryAfter);
public sealed class TournamentState(TournamentPlan plan)
{
    public TournamentPlan Plan { get; set; } = plan;
    public long Revision { get; set; } = 1;
    public List<TournamentAttempt> Attempts { get; init; } = [];
    public List<TournamentDecision> Decisions { get; init; } = [];
    public List<TournamentNotice> Notices { get; init; } = [];
    public Dictionary<Guid, Guid> AssignedEntries { get; init; } = [];
    public TournamentEventSettings? Event { get; set; }
    public long EventRevision { get; set; } = 1;
    public List<System.Text.Json.Nodes.JsonObject> PrivateMaps { get; init; } = [];
    public List<TournamentSubmissionReceipt> SubmissionReceipts { get; init; } = [];
    public long LastSubmissionOrder { get; set; }
    public Dictionary<Guid, DateTimeOffset> ConfirmedEntries { get; init; } = [];
    public TournamentQualificationSelection? Qualification { get; set; }
    public TournamentBracketConfirmation? Bracket { get; set; }
    public bool QualificationReviewRequired { get; set; }
    public List<TournamentQualificationConflict> QualificationConflicts { get; init; } = [];
    public List<TournamentReviewResolution> ReviewResolutions { get; init; } = [];
    public DateTimeOffset? MainCompletedAt { get; set; }
    public List<TournamentMainResultConflict> MainResultConflicts { get; init; } = [];
    public List<TournamentRecoveryEvent> RecoveryEvents { get; init; } = [];

    public ExecutionRequest Execution(TournamentAttempt attempt)
    {
        if (attempt.TestInputs is { } test) return test.Request;
        var fixture = Plan.Fixtures.Single(f => f.Id == attempt.FixtureId);
        var map = Plan.Maps.Single(m => m.Id == fixture.MapId);
        return new()
        {
            ContractVersion = Protocol.Version, RequestId = attempt.RequestId, MatchId = attempt.ExecutionId,
            Scope = new() { Kind = "user", SubjectId = Plan.AdministratorId },
            Map = map.Map, Participants = attempt.Participants,
            Options = new() { Mode = "tournament", BlackMatter = map.BlackMatter, DestroyWalls = map.DestroyWalls },
            Tournament = new(Plan.Id, fixture.Id, attempt.Number, attempt.Purpose, map.Seed)
        };
    }

    public SourceReference[] FrozenSources(TournamentAttempt attempt) => attempt.TestInputs?.Sources ?? attempt.Participants.Select(player =>
    {
        var binding = player.Tournament!;
        return binding.SubmissionId is { } submission ? Plan.Submissions.Single(s => s.Id == submission).Source :
            Plan.Bots.Single(b => b.Id == binding.BotId).Source;
    }).ToArray();

    public Guid? EntryFor(TournamentSlot slot) => slot.EntryId ?? (AssignedEntries.TryGetValue(slot.Id, out var entry) ? entry : null);
}

public interface ITournamentStore
{
    Task CreateAsync(TournamentPlan plan, CancellationToken token = default, TournamentEventSettings? eventSettings = null);
    Task<TournamentState?> GetAsync(Guid tournamentId, CancellationToken token = default);
    Task<TournamentState[]> ListAsync(CancellationToken token = default);
    Task<Guid[]> DueRegistrationsAsync(DateTimeOffset now, CancellationToken token = default);
    Task<Guid[]> QualificationCandidatesAsync(DateTimeOffset now, CancellationToken token = default);
    Task<Guid[]> MainRoundCandidatesAsync(DateTimeOffset now, CancellationToken token = default);
    Task<TournamentBanner?> GetBannerAsync(CancellationToken token = default);
    Task SetBannerAsync(TournamentBanner? banner, CancellationToken token = default);
    Task<TournamentExecutionIndex?> FindExecutionAsync(Guid executionId, CancellationToken token = default);
    Task<bool> HasExecutionsAsync(CancellationToken token = default);
    Task<TournamentExecutionIndex[]> PendingAsync(int limit = 32, CancellationToken token = default, Guid[]? excludedTournaments = null);
    Task<(TournamentState State, TournamentSubmissionReceipt? Receipt)> ChangeSubmissionAsync(Guid tournamentId, Guid userId,
        Guid requestId, Func<TournamentState, TournamentSubmissionReceipt?, TournamentSubmissionReceipt?> change, CancellationToken token = default);
    Task<TournamentSubmission?> FindSubmissionVersionAsync(Guid tournamentId, Guid userId, string algorithmId, int revision,
        string language, string sourceHash, CancellationToken token = default);
    // Mutations are synchronous and confined to a single tournament transaction.
    // All execution I/O and source copying occur outside that transaction.
    Task<T> ChangeAsync<T>(Guid tournamentId, Func<TournamentState, T> change, CancellationToken token = default);
}

internal static class TournamentRecords
{
    internal static bool Pending(TournamentAttempt attempt) => attempt.State is "reserved" or "prepared" or "running" or "awaiting-records" or "cancelling";
    internal static bool PendingFinalization(TournamentAttempt attempt) => !Pending(attempt) && attempt.CleanupConfirmed && !attempt.FinalizationComplete;
    internal static TournamentExecutionIndex Index(Guid tournament, TournamentAttempt attempt) =>
        new(tournament, attempt.FixtureId, attempt.ExecutionId, attempt.State, attempt.RetryAfter);
    internal static string Json<T>(T value) => JsonSerializer.Serialize(value, Protocol.JsonOptions);
    internal static bool CurrentSubmission(TournamentState state, TournamentSubmissionReceipt receipt) =>
        state.Plan.Submissions.Any(s => s.Id == receipt.Submission.Id);
    internal static bool SameVersion(TournamentSubmissionReceipt receipt, string algorithmId, int revision, string language, string sourceHash) =>
        receipt.Submission.AlgorithmId == algorithmId && receipt.Submission.Revision == revision &&
        receipt.Submission.Language == language && receipt.Submission.Source.Sha256 == sourceHash;
    internal static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Protocol.JsonOptions)
        ?? throw new InvalidDataException("Invalid stored tournament record.");
    internal static TournamentState ReadState(Guid id, string json)
    {
        var state = Read<TournamentState>(json);
        if (state.Plan is null || state.Plan.Id != id || state.Plan.Entries is null || state.Plan.Submissions is null ||
            state.Plan.Bots is null || state.Plan.Rounds is null || state.Plan.Groups is null || state.Plan.Slots is null ||
            state.Plan.Maps is null || state.Plan.Fixtures is null || state.Attempts is null ||
            state.Attempts.Any(attempt => attempt is null) || state.Attempts.Select(attempt => attempt.ExecutionId).Distinct().Count() != state.Attempts.Count ||
            state.Plan.Submissions.Any(submission => submission is null) ||
            state.ConfirmedEntries is null || state.SubmissionReceipts is null || state.PrivateMaps is null ||
            state.Notices is null || state.Decisions is null || state.AssignedEntries is null || state.MainResultConflicts is null ||
            state.QualificationConflicts is null || state.ReviewResolutions is null || state.RecoveryEvents is null)
            throw new InvalidDataException("Incomplete stored tournament record.");
        return state;
    }
    internal static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new ServiceFault(409, message, "tournament_conflict");
    }
    internal static void Unique(IEnumerable<Guid> values)
    {
        var set = new HashSet<Guid>();
        foreach (var value in values) Require(value != Guid.Empty && set.Add(value), "대회 데이터 식별자가 중복되거나 없습니다.");
    }
    internal static void Source(SourceReference source)
    {
        Require(source.SourceKey != Guid.Empty && source.ByteLength >= 0 && source.Sha256.Length == 64 &&
            source.Sha256.All(char.IsAsciiHexDigit), "고정 출전 코드 참조가 올바르지 않습니다.");
    }

    internal static void Validate(TournamentPlan plan)
    {
        Require(plan.Id != Guid.Empty && plan.AdministratorId != Guid.Empty && !string.IsNullOrWhiteSpace(plan.Name) &&
            plan.Name.Length <= 128 && plan.SubmissionDeadline <= plan.StartsAt, "대회 기본 설정을 확인하세요.");
        foreach (var ids in new[] { plan.Entries.Select(e => e.Id), plan.Submissions.Select(s => s.Id), plan.Bots.Select(b => b.Id),
            plan.Rounds.Select(r => r.Id), plan.Groups.Select(g => g.Id), plan.Slots.Select(s => s.Id),
            plan.Maps.Select(m => m.Id), plan.Fixtures.Select(f => f.Id) }) Unique(ids);
        Unique(plan.Entries.Select(e => e.UserId));
        Unique(plan.Submissions.Select(s => s.EntryId));
        Require(plan.Submissions.Select(s => s.SubmissionOrder).Distinct().Count() == plan.Submissions.Length &&
            plan.Submissions.All(s => s.SubmissionOrder > 0 && s.Revision > 0 && s.SubmittedAt <= plan.SubmissionDeadline &&
                s.Language is "javascript" or "csharp" && plan.Entries.Any(e => e.Id == s.EntryId)), "확정 출전본을 확인하세요.");
        foreach (var submission in plan.Submissions) Source(submission.Source);
        foreach (var bot in plan.Bots) { Require(bot.Language is "javascript" or "csharp", "봇 언어를 확인하세요."); Source(bot.Source); }
        Require(plan.Rounds.Select(r => r.Order).Distinct().Count() == plan.Rounds.Length &&
            plan.Rounds.All(r => r.Order >= 0 && r.Kind is "qualifier" or "round16" or "quarterfinal" or "semifinal" or "final"),
            "라운드 구성을 확인하세요.");
        foreach (var group in plan.Groups)
        {
            Require(plan.Rounds.Any(r => r.Id == group.RoundId) && group.AdvanceCount is >= 0 and <= 4, "조 구성을 확인하세요.");
            Require(plan.Groups.Count(g => g.RoundId == group.RoundId && g.Order == group.Order) == 1, "조 순서가 중복되었습니다.");
        }
        foreach (var slot in plan.Slots)
        {
            Require(plan.Groups.Any(g => g.Id == slot.GroupId) && slot.StartSlot is >= 0 and <= 3 &&
                !string.IsNullOrWhiteSpace(slot.CharacterId),
                "출전 자리를 확인하세요.");
            int bindings = (slot.EntryId.HasValue ? 1 : 0) + (slot.BotId.HasValue ? 1 : 0) + (slot.FromGroupId.HasValue ? 1 : 0);
            Require(bindings == 1 && slot.FromGroupId.HasValue == slot.FromRank.HasValue &&
                (slot.EntryId is null || plan.Entries.Any(e => e.Id == slot.EntryId)) &&
                (slot.BotId is null || plan.Bots.Any(b => b.Id == slot.BotId)), "출전 자리의 참가자 또는 진출 연결을 확인하세요.");
            if (slot.FromGroupId is { } from)
            {
                var upstream = plan.Groups.SingleOrDefault(g => g.Id == from);
                var downstream = plan.Groups.Single(g => g.Id == slot.GroupId);
                Require(upstream is not null && slot.FromRank >= 1 && slot.FromRank <= upstream.AdvanceCount &&
                    plan.Rounds.Single(r => r.Id == upstream.RoundId).Order < plan.Rounds.Single(r => r.Id == downstream.RoundId).Order &&
                    plan.Slots.Count(s => s.FromGroupId == from && s.FromRank == slot.FromRank) == 1, "진출 자리 연결이 올바르지 않습니다.");
            }
        }
        Require(plan.Maps.Where(m => m.Kind != "tiebreak").Select(m => (m.RoundId, m.Kind, m.Leg)).Distinct().Count() ==
            plan.Maps.Count(m => m.Kind != "tiebreak") &&
            plan.Maps.Select(m => (m.Map.Id, m.Map.Revision)).Distinct().Count() == plan.Maps.Length,
            "대회 차전 맵이 중복되었습니다.");
        foreach (var map in plan.Maps)
            Require(plan.Rounds.Any(r => r.Id == map.RoundId) && map.Leg > 0 &&
                map.Kind is "regular" or "qualifier" or "tiebreak" && map.Map.Revision > 0 &&
                map.Map.Columns is >= 4 and <= 40 && map.Map.Rows is >= 4 and <= 30 &&
                map.Map.Tiles.Length == map.Map.Columns * map.Map.Rows, "대회 맵 배정을 확인하세요.");
        var layouts = new HashSet<(int Columns, int Rows, string Tiles)>();
        foreach (var assignment in plan.Maps)
        {
            var map = assignment.Map;
            Require(layouts.Add((map.Columns, map.Rows, string.Join(',', map.Tiles))),
                "같은 크기와 타일 배치의 맵을 여러 차전 또는 결정전에 배정할 수 없습니다.");
        }
        foreach (var fixture in plan.Fixtures)
        {
            var group = plan.Groups.SingleOrDefault(g => g.Id == fixture.GroupId);
            var map = plan.Maps.SingleOrDefault(m => m.Id == fixture.MapId);
            Require(group is not null && map is not null && map.RoundId == group.RoundId &&
                map.Kind == fixture.Kind && map.Leg == fixture.Leg &&
                fixture.SlotIds.Length is 2 or 4 && fixture.SlotIds.Distinct().Count() == fixture.SlotIds.Length &&
                fixture.SlotIds.All(id => plan.Slots.Any(s => s.Id == id && s.GroupId == group.Id)),
                "공식 차전과 맵·출전 자리 연결을 확인하세요.");
            Require(fixture.SlotIds.Select(id => plan.Slots.Single(s => s.Id == id).StartSlot).Distinct().Count() == fixture.SlotIds.Length,
                "한 차전의 시작 위치가 중복되었습니다.");
            Require(plan.Fixtures.Count(f => f.GroupId == fixture.GroupId && f.Kind == fixture.Kind && f.Leg == fixture.Leg) == 1,
                "조별 차전이 중복되었습니다.");
            if (fixture.Kind == "tiebreak")
                Require(plan.Fixtures.Count(f => f.MapId == fixture.MapId) == 1, "결정전 전용 맵은 한 차전에만 배정할 수 있습니다.");
        }
    }
}

// Scan errors are sampled per record so a damaged event is reported without
// flooding the logs on every reconciliation pass. Records remain recoverable.
internal sealed class TournamentReadFailures(ILogger? logger)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> reported = new();
    internal static bool IsRecordFailure(Exception error) =>
        error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException;
    internal void Report(Guid id, Exception error)
    {
        if (reported.TryAdd(id, 0))
            logger?.LogWarning("Tournament {Id} cannot be read ({ErrorType}). Other tournaments remain available.", id, error.GetType().Name);
    }
    internal void Recovered(Guid id)
    {
        if (reported.TryRemove(id, out _)) logger?.LogInformation("Tournament {Id} is readable again.", id);
    }
}
