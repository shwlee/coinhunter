using System.Globalization;
using System.Text.Json.Nodes;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Operations.Api.Services;

public sealed record TournamentPublicPlayer(int? PlayerId, int StartSlot, string CharacterId, string Nickname,
    string? AlgorithmName, string Language, bool Bot, bool Mine, int? Score);
public sealed record TournamentPublicGame(Guid ExecutionId, Guid GroupId, string Round, int GroupOrder, string Kind,
    int Leg, string State, bool ReplayAvailable, TournamentPublicPlayer[] Players);
public sealed record TournamentSpectatorUpdate(string State, SpectatorSnapshot? Snapshot, bool Terminal);
public sealed record TournamentSpectatorBinding(TournamentState State, TournamentAttempt Attempt, TournamentPublicGame Game);

// Read-only tournament projections. Public viewers never receive execution
// registration, arbitrary algorithm names returned by runners, raw journals,
// map identifiers or any of the private administrator trial data.
public sealed class TournamentSpectatingService(TournamentEventService events, ExecutionClient execution, ITournamentExecutionGateway gateway)
{
    private const int PageSize = 10;

    private static bool Viewable(TournamentAttempt attempt) => attempt.Purpose == "official" &&
        (attempt.State == "accepted" && attempt.Result is not null || attempt.State is "reserved" or "prepared" or "running" or "awaiting-records" or "cancelling");

    private static TournamentPublicPlayer Player(TournamentState state, Guid user, int? playerId, int startSlot, string character,
        Guid? entryId, Guid? botId, int? score)
    {
        if (botId is { } bot)
        {
            var definition = state.Plan.Bots.Single(b => b.Id == bot);
            return new(playerId, startSlot, character, definition.Name, null, definition.Language, true, false, score);
        }
        var entry = state.Plan.Entries.Single(e => e.Id == entryId);
        var submission = state.Plan.Submissions.Single(s => s.EntryId == entry.Id);
        return new(playerId, startSlot, character, entry.Nickname, submission.Name, submission.Language,
            false, entry.UserId == user, score);
    }

    private static TournamentPublicGame Describe(TournamentState state, TournamentAttempt attempt, Guid user)
    {
        var fixture = state.Plan.Fixtures.Single(f => f.Id == attempt.FixtureId);
        var group = state.Plan.Groups.Single(g => g.Id == fixture.GroupId);
        var round = state.Plan.Rounds.Single(r => r.Id == group.RoundId);
        return new(attempt.ExecutionId, group.Id, round.Kind, group.Order, fixture.Kind, fixture.Leg, attempt.State,
            attempt.State == "accepted" && attempt.Result is not null,
            attempt.Participants.OrderBy(p => p.PlayerId).Select(p =>
            {
                var binding = p.Tournament!;
                var entry = binding.SubmissionId is { } submission ? state.Plan.Submissions.Single(s => s.Id == submission).EntryId : (Guid?)null;
                var score = attempt.State == "accepted" ? attempt.Result?.Players.Single(r => r.PlayerId == p.PlayerId).Score : null;
                return Player(state, user, p.PlayerId, p.StartSlot, p.CharacterId, entry, binding.BotId, score);
            }).ToArray());
    }

    private static object Page<T>(IEnumerable<T> source, int page)
    {
        if (page < 1 || page > int.MaxValue / PageSize) throw new ServiceFault(400, "페이지 번호를 확인하세요.");
        var items = source.ToArray();
        return new { page, pageSize = PageSize, total = items.Length, items = items.Skip((page - 1) * PageSize).Take(PageSize) };
    }

    public async Task<object> Games(Guid id, Guid user, string state, int page, CancellationToken token)
    {
        if (state is not ("live" or "completed")) throw new ServiceFault(400, "경기 목록 종류를 확인하세요.");
        var tournament = await events.Get(id, false, token);
        var attempts = tournament.Attempts.Where(a => Viewable(a) && (state == "completed" ? a.State == "accepted" : a.State != "accepted"));
        var ordered = state == "completed" ? attempts.OrderByDescending(a => a.Result!.AdoptedAt) :
            attempts.OrderBy(a => a.State == "running" ? 0 : 1).ThenBy(a => a.ReservedAt);
        // Paginate the lightweight attempt list before projecting participant metadata.
        if (page < 1 || page > int.MaxValue / PageSize) throw new ServiceFault(400, "페이지 번호를 확인하세요.");
        return new { page, pageSize = PageSize, total = ordered.Count(),
            items = ordered.Skip((page - 1) * PageSize).Take(PageSize).Select(a => Describe(tournament, a, user)) };
    }

    public async Task<object> Qualification(Guid id, Guid user, int page, CancellationToken token)
    {
        var state = await events.Get(id, false, token);
        if (state.Event!.ClosedAt is null || state.Plan.Submissions.Length <= 64) return Page(Array.Empty<object>(), page);
        var entries = state.Plan.Entries.ToDictionary(e => e.Id);
        var fixtures = state.Plan.Fixtures.Where(f => f.Kind == "qualifier").ToDictionary(f => f.GroupId);
        var qualifierSlots = state.Plan.Slots.Where(s => s.EntryId.HasValue && fixtures.ContainsKey(s.GroupId)).ToDictionary(s => s.EntryId!.Value);
        var attempts = state.Attempts.Where(a => a.Purpose == "official").GroupBy(a => a.FixtureId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(a => a.Number).First());
        var ranks = state.Qualification?.Rankings.ToDictionary(r => r.EntryId) ?? [];
        var rows = state.Plan.Submissions.Select(s =>
        {
            TournamentAttempt? attempt = null;
            if (qualifierSlots.TryGetValue(s.EntryId, out var slot)) attempts.TryGetValue(fixtures[slot.GroupId].Id, out attempt);
            ranks.TryGetValue(s.EntryId, out var rank);
            var player = attempt?.State == "accepted" ? attempt.Result?.Players.Single(p => p.EntryId == s.EntryId) : null;
            return new
            {
                nickname = entries[s.EntryId].Nickname, algorithmName = s.Name, s.Language, mine = entries[s.EntryId].UserId == user,
                state = attempt?.State ?? "waiting", score = player?.Score, rank = rank?.Rank, selected = rank?.Selected,
                timingNs = rank?.TimingNs, submissionOrder = rank?.SubmissionOrder,
                executionId = attempt is not null && Viewable(attempt) ? (Guid?)attempt.ExecutionId : null
            };
        }).OrderBy(r => r.rank ?? int.MaxValue).ThenByDescending(r => r.score).ThenBy(r => r.nickname, StringComparer.Ordinal);
        return Page(rows, page);
    }

    public async Task<object> Bracket(Guid id, Guid user, CancellationToken token)
    {
        var state = await events.Get(id, false, token);
        if (state.Bracket is null) return new { rounds = Array.Empty<object>() };
        var layout = TournamentCompetition.ConfirmedLayout(state);
        var groups = layout.Groups.ToDictionary(g => g.Id);
        var rounds = state.Plan.Rounds.ToDictionary(r => r.Id);
        var progress = TournamentMainRounds.Progress(state, DateTimeOffset.UtcNow).ToDictionary(g => g.GroupId);
        var result = layout.Groups.GroupBy(g => g.RoundId).OrderBy(g => rounds[g.Key].Order).Select(round => new
        {
            round = rounds[round.Key].Kind,
            total = round.Count(), completed = round.Count(g => progress[g.Id].Decision is not null),
            groups = round.OrderBy(g => g.Order).Select(group =>
            {
                var status = progress[group.Id];
                var ranks = status.Rankings.ToDictionary(r => r.EntryId);
                return new
                {
                    group.Id, group.Order, group.AdvanceCount, status.State, status.RegularCompleted, status.RegularTotal,
                    basis = status.Decision?.Basis,
                    slots = layout.Slots.Where(s => s.GroupId == group.Id).OrderBy(s => s.StartSlot).Select(slot =>
                    {
                        var entry = state.EntryFor(slot);
                        TournamentRank? rank = null;
                        if (entry.HasValue) ranks.TryGetValue(entry.Value, out rank);
                        return new
                        {
                            slot.StartSlot,
                            player = entry.HasValue || slot.BotId.HasValue ? Player(state, user, null, slot.StartSlot, slot.CharacterId, entry, slot.BotId, null) : null,
                            from = slot.FromGroupId is { } from ? new { groupId = from, round = rounds[groups[from].RoundId].Kind,
                                order = groups[from].Order, rank = slot.FromRank } : null,
                            ranking = rank is null ? null : new { rank.Rank, rank.Score, rank.TiebreakScore, rank.TimingNs, rank.SubmissionOrder,
                                confirmed = status.Decision is not null }
                        };
                    }),
                    next = layout.Slots.Where(s => s.FromGroupId == group.Id).OrderBy(s => s.FromRank).Select(s => new
                    { groupId = s.GroupId, round = rounds[groups[s.GroupId].RoundId].Kind, order = groups[s.GroupId].Order, rank = s.FromRank }),
                    games = status.Fixtures.Select(f =>
                    {
                        var attempt = f.ExecutionId.HasValue ? state.Attempts.Single(a => a.ExecutionId == f.ExecutionId) : null;
                        return new { f.Kind, f.Leg, f.State, game = attempt is not null && Viewable(attempt) ? Describe(state, attempt, user) : null };
                    })
                };
            })
        });
        return new { rounds = result };
    }

    public async Task<TournamentSpectatorBinding> Require(Guid tournamentId, Guid executionId, Guid user, CancellationToken token)
    {
        var state = await events.Get(tournamentId, false, token);
        var attempt = state.Attempts.SingleOrDefault(a => a.ExecutionId == executionId && Viewable(a))
            ?? throw new ServiceFault(404, "관전할 공식 경기를 찾을 수 없습니다.");
        return new(state, attempt, Describe(state, attempt, user));
    }

    public async Task<TournamentSpectatorUpdate> Live(TournamentSpectatorBinding binding, int afterSequence, bool hasStarted, CancellationToken token)
    {
        var attempt = binding.Attempt;
        if (attempt.State == "accepted") return new("accepted", null, true);
        JsonObject view;
        try
        {
            view = await execution.Call(HttpMethod.Get, $"/internal/v1/matches/{attempt.ExecutionId}?afterSequence={afterSequence}",
                token: token, waitForSnapshot: true);
        }
        catch (ServiceFault fault) when (fault.Status == 404)
        { return new(binding.Game.State, null, false); }
        if (view.Text("id") != attempt.ExecutionId.ToString())
            throw new InvalidDataException("Spectator execution identity mismatch.");
        SpectatorSnapshot? snapshot = null;
        if (view["snapshot"] is JsonObject current && current["game"] is JsonObject game &&
            current.Int("sequence", -1) > afterSequence)
        {
            bool started = game.Text("status") is "playing" or "hurryup" or "finished";
            if (started && !hasStarted)
            {
                if (await gateway.Record(attempt.ExecutionId, token) is { } record)
                {
                    TournamentTransitions.RequireRecordIdentity(binding.State, attempt, record);
                    started = game.Text("status") != "finished" || record.Progress.StartedEventMs.HasValue;
                }
                else started = false;
            }
            if (started) snapshot = new(current.Int("sequence"), SpectatorFrames.Project(game, binding.State.Execution(attempt)));
        }
        if (view.Bool("resultFinalized")) return new("awaiting-records", snapshot, true);
        string state = view.Text("state") switch { "prepared" => "prepared", "running" => "running", "closed" => "awaiting-records", _ => "reserved" };
        return new(state, snapshot, false);
    }

    public async Task<ReplayPage> Replay(TournamentSpectatorBinding binding, int? offset, double? atMs, CancellationToken token)
    {
        var attempt = binding.Attempt;
        if (attempt.State != "accepted" || attempt.Result is not { } official)
            throw new ServiceFault(409, "확정된 공식 경기만 재생할 수 있습니다.");
        if (offset < 0 || atMs is { } time && (!double.IsFinite(time) || time < 0) || offset.HasValue && atMs.HasValue)
            throw new ServiceFault(400, "재생 위치를 확인하세요.");
        var record = await gateway.Record(attempt.ExecutionId, token) ?? throw new ServiceFault(404, "게임 기록을 찾을 수 없습니다.");
        TournamentTransitions.RequireRecordIdentity(binding.State, attempt, record);
        var query = $"version={official.ResultVersion}" + (offset.HasValue ? $"&offset={offset.Value}" :
            atMs.HasValue ? "&atMs=" + atMs.Value.ToString("R", CultureInfo.InvariantCulture) : "");
        var page = await execution.Read<ReplayPage>($"/internal/v1/game-records/{attempt.ExecutionId}/replay?{query}", token);
        if (page.ExecutionId != attempt.ExecutionId || page.TournamentId != binding.State.Plan.Id || page.FixtureId != attempt.FixtureId ||
            page.ResultVersion != official.ResultVersion || !page.FinalScores.Select(s => (s.PlayerId, s.Score))
                .SequenceEqual(official.Players.OrderBy(p => p.PlayerId).Select(p => (p.PlayerId, p.Score))))
            throw new ServiceFault(409, "공식 판정과 재생 기록이 일치하지 않습니다.", "replay_unavailable");
        return page;
    }
}
