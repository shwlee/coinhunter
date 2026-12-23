using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Infrastructure;

public sealed record SpectatorEffect(int Type, int Remaining);
public sealed record SpectatorAction(string Type, int From, int To, double StartedAt, double EndsAt);
public sealed record SpectatorPlayer(int Id, string CharacterId, int Position, int Facing, int Score, int Turn,
    SpectatorEffect? Effect, SpectatorAction? Action, double? CoinBurstAt, int? CoinBurstValue,
    int? CoinBurstPosition, bool CoinBurstBoosted);
public sealed record SpectatorGame(int Columns, int Rows, int[] Tiles, int[] Items, Dictionary<int, double> CoinAppearances,
    SpectatorPlayer[] Players, string Status, double ServerTime, double RemainingMs);
public sealed record SpectatorSnapshot(int Sequence, SpectatorGame Game);
public sealed record SpectatorReplayFrame(int Index, double TimeMs, SpectatorGame Game);
public sealed record ReplayPage(Guid ExecutionId, Guid TournamentId, Guid FixtureId, int ResultVersion, int TotalFrames,
    double DurationMs, ParticipantScore[] FinalScores, SpectatorReplayFrame[] Frames);

// The board renderer consumes this explicit projection. Engine logs, runtime
// names, debug output, map identifiers, arbitrary objects and algorithm state
// never cross the public spectator boundary.
public static class SpectatorFrames
{
    private static int Integer(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var number)
        ? number : throw new InvalidDataException("Invalid spectator integer.");
    private static double Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number)
        ? number : throw new InvalidDataException("Invalid spectator time.");
    private static int Position(JsonNode? node, int size)
    {
        int value = Integer(node);
        if (value < 0 || value >= size) throw new InvalidDataException("Invalid spectator position.");
        return value;
    }
    private static SpectatorAction? Action(JsonNode? node, int size)
    {
        if (node is null) return null;
        if (node is not JsonObject value || value.Text("type") is not ("penalty" or "jump" or "jump-failed" or "confused" or "move" or "break"))
            throw new InvalidDataException("Invalid spectator action.");
        double start = Number(value["startedAt"]), end = Number(value["endsAt"]);
        if (end <= start) throw new InvalidDataException("Invalid action interval.");
        return new(value.Text("type"), Position(value["from"], size), Position(value["to"], size), start, end);
    }

    public static SpectatorGame Project(JsonObject game, ExecutionRequest request)
    {
        int columns = Integer(game["columns"]), rows = Integer(game["rows"]);
        if (columns != request.Map.Columns || rows != request.Map.Rows || game.Text("status") is not ("playing" or "hurryup" or "finished"))
            throw new InvalidDataException("Game is not a started spectator board.");
        int size = columns * rows;
        var tiles = (game["tiles"] as JsonArray ?? throw new InvalidDataException("Missing tiles.")).Select(Integer).ToArray();
        var items = (game["items"] as JsonArray ?? throw new InvalidDataException("Missing items.")).Select(Integer).ToArray();
        if (tiles.Length != size || tiles.Any(t => t is not (-1 or 0 or 10 or 30 or 100 or 200 or 500)) ||
            items.Length != 4 || items.Any(i => i < -1 || i >= size))
            throw new InvalidDataException("Invalid spectator board.");
        var appearances = new Dictionary<int, double>();
        if (game["coinAppearances"] is JsonObject coins)
            foreach (var (key, value) in coins)
                if (int.TryParse(key, out var position) && position >= 0 && position < size) appearances.Add(position, Number(value));
        var players = game["players"] as JsonArray ?? throw new InvalidDataException("Missing spectator players.");
        if (players.Count != request.Participants.Length) throw new InvalidDataException("Incomplete spectator players.");
        var seen = new HashSet<int>();
        var projected = new List<SpectatorPlayer>();
        foreach (var player in players.OfType<JsonObject>())
        {
            int id = Integer(player["id"]), facing = Integer(player["facing"]), score = Integer(player["score"]), turn = Integer(player["turn"]);
            var participant = request.Participants.SingleOrDefault(p => p.PlayerId == id);
            if (participant is null || !seen.Add(id) || facing is < 0 or > 3 || score < 0 || turn < 0)
                throw new InvalidDataException("Invalid spectator player.");
            SpectatorEffect? effect = null;
            if (player["effect"] is JsonObject active)
            {
                int type = Integer(active["type"]), remaining = Integer(active["remaining"]);
                if (type is < 0 or > 3 || remaining < 0) throw new InvalidDataException("Invalid spectator effect.");
                effect = new(type, remaining);
            }
            projected.Add(new(id, participant.CharacterId, Position(player["position"], size), facing, score, turn,
                effect, Action(player["action"], size),
                player["coinBurstAt"] is { } at ? Number(at) : null,
                player["coinBurstValue"] is { } value ? Integer(value) : null,
                player["coinBurstPosition"] is { } pos ? Position(pos, size) : null,
                player.Bool("coinBurstBoosted")));
        }
        if (projected.Count != players.Count) throw new InvalidDataException("Incomplete spectator players.");
        return new(columns, rows, tiles, items, appearances, projected.OrderBy(p => p.Id).ToArray(), game.Text("status"),
            Number(game["serverTime"]), Math.Max(0, Number(game["remainingMs"])));
    }

    // The journal contains full settled boards and action-start events. Add
    // the recorded action to the previous board so replay can animate the
    // movement between committed snapshots without running user code.
    public static SpectatorGame BeginAction(SpectatorGame game, JsonObject payload)
    {
        int id = Integer(payload["player"]);
        var action = Action(payload["action"], game.Columns * game.Rows) ?? throw new InvalidDataException("Missing recorded action.");
        if (!game.Players.Any(p => p.Id == id) || action.StartedAt < game.ServerTime)
            throw new InvalidDataException("Invalid recorded action identity or time.");
        int offset = action.To - action.From;
        int? facing = payload["facing"] is { } direction ? Integer(direction) : null;
        if (facing is < 0 or > 3) throw new InvalidDataException("Invalid recorded facing.");
        return game with
        {
            ServerTime = action.StartedAt,
            RemainingMs = Math.Max(0, game.RemainingMs - (action.StartedAt - game.ServerTime)),
            Players = game.Players.Select(p => p.Id == id ? p with
            {
                Action = action, Turn = Integer(payload["turn"]),
                Facing = facing ?? (action.Type is "move" or "break" ? offset == -1 ? 0 : offset == -game.Columns ? 1 : offset == 1 ? 2 : 3 : p.Facing)
            } : p).ToArray()
        };
    }
}
