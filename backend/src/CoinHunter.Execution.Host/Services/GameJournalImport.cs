using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Execution.Host.Services;

// Shared projection for historical import and the subsequent live journal
// ingestor. Only the current turn/call per participant and the bounded batch
// being emitted must be kept in memory.
internal sealed class GameJournalProjection(ExecutionRequest request, bool privateStream = false)
{
    private readonly Dictionary<int, GameTurn> currentTurns = [];
    private readonly Dictionary<int, GameMoveCall> currentCalls = [];
    private readonly Dictionary<int, long> lastCallIds = [];
    private readonly Dictionary<int, int> scores = request.Participants.ToDictionary(p => p.PlayerId, _ => 0);
    private readonly List<GameJournalEntry> entries = [];
    private readonly Dictionary<int, GameParticipant> participants = [];
    private readonly HashSet<int> initializationFailures = [];
    private readonly Dictionary<(int Player, int Turn), GameTurn> turns = [];
    private readonly Dictionary<(Guid Run, long Call), GameMoveCall> calls = [];
    private GameProgress progress = new("accepted");
    private bool progressChanged;
    private bool prepared;
    private bool started;
    private bool finished;
    private long sequence;
    public int Count => entries.Count;
    public long Sequence => sequence;

    public void Add(byte[] line)
    {
        var entry = JsonNode.Parse(line) as JsonObject ?? throw Invalid();
        var seq = Long(entry, "seq");
        if (seq != sequence + 1) throw Invalid();
        var type = entry.Text("type");
        if (string.IsNullOrEmpty(type)) throw Invalid();
        var payload = entry["payload"] as JsonObject ?? throw Invalid();
        if (privateStream && (entry.Int("schemaVersion") != 1 ||
            (seq == 1) != (type == "execution-created"))) throw Invalid();
        sequence = seq;
        entries.Add(new(seq, Convert.ToHexString(SHA256.HashData(line)).ToLowerInvariant(), type));
        switch (type)
        {
            case "execution-created":
                if (payload.Text("matchId") != request.MatchId.ToString() ||
                    payload.Text("requestId") != request.RequestId.ToString()) throw Invalid();
                if (privateStream && (!Same(payload["participants"], request.Participants) ||
                    !Same(payload["map"], request.Map))) throw Invalid();
                if (privateStream && request.Tournament is { } tournament &&
                    (!Same(payload["tournament"], tournament) || payload.Text("randomSeed") != tournament.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    throw Invalid();
                if (payload["environment"] is not null || payload["randomSeed"] is not null)
                    SetProgress(progress with { Environment = payload["environment"]?.Deserialize<GameExecutionEnvironment>(Protocol.JsonOptions),
                        RandomSeed = payload["randomSeed"]?.GetValue<string>() });
                break;
            case "prepared":
                if (privateStream && (prepared || started || finished)) throw Invalid();
                prepared = true;
                var failures = new Dictionary<int, string>();
                if (payload["initializationFailures"] is JsonArray failed)
                    foreach (var item in failed)
                    {
                        int playerId = item.Int("playerId", -1);
                        string reason = item.Text("reason");
                        if (request.Tournament is null || request.Participants.SingleOrDefault(p => p.PlayerId == playerId)?.Tournament?.SubmissionId is null ||
                            !ContractValidation.InitializationFailure(reason) || !failures.TryAdd(playerId, reason))
                            throw Invalid();
                        initializationFailures.Add(playerId);
                    }
                foreach (var player in request.Participants)
                {
                    var display = (payload["players"] as JsonArray)?.FirstOrDefault(p => p.Int("id", -1) == player.PlayerId);
                    var runner = (payload["runners"] as JsonArray)?.FirstOrDefault(r => r.Int("playerId", -1) == player.PlayerId);
                    var artifact = (payload["artifacts"] as JsonArray)?.SingleOrDefault(r => r.Int("playerId", -1) == player.PlayerId)?["artifact"];
                    var failure = failures.GetValueOrDefault(player.PlayerId);
                    if (runner is not null && (runner.Text("runId") != player.RunId.ToString() || runner.Text("language") != player.Language))
                        throw Invalid();
                    if (privateStream && (artifact is null || display is null ||
                        artifact.Text("language") != player.Language || !Same(artifact["source"], player.Source) ||
                        (failure is null
                            ? runner is null || runner.Text("gameId") != request.MatchId.ToString() ||
                              artifact.Text("adapterVersion") != runner.Text("adapterVersion") ||
                              !JsonNode.DeepEquals(artifact["runtime"], runner["runtime"])
                            : runner is not null || display.Text("executionState") != "disabled" ||
                              display.Text("executionReason") != failure || display.Int("score", -1) != 0)))
                        throw Invalid();
                    participants[player.PlayerId] = new(player, display?.Text("role"),
                        runner is null ? null : JsonSerializer.SerializeToElement(runner, Protocol.JsonOptions),
                        artifact is null ? null : JsonSerializer.SerializeToElement(artifact, Protocol.JsonOptions), failure);
                }
                SetProgress(progress with { State = "prepared" });
                break;
            case "started":
                if (privateStream && (!prepared || started || finished)) throw Invalid();
                started = true;
                SetProgress(progress with { State = "running", StartedEventMs = Double(entry, "timeMs"), StartedAt = entry["utc"]?.GetValue<DateTimeOffset>() });
                break;
            case "finished":
                if (privateStream && (finished || payload.Text("reason") == "coins-collected" && !started)) throw Invalid();
                finished = true;
                SetProgress(progress with { State = payload.Text("reason") == "coins-collected" ? "finished" : "aborted",
                    FinishedEventMs = Double(entry, "timeMs"), EndedAt = entry["utc"]?.GetValue<DateTimeOffset>() });
                break;
            case "turn-requested":
            {
                int player = Player(payload), turn = Int(payload, "turn");
                if (initializationFailures.Contains(player)) throw Invalid();
                if (privateStream && (!started || finished ||
                    (currentTurns.TryGetValue(player, out var previous)
                        ? turn != previous.Turn + 1 || previous.State is not ("completed" or "unavailable")
                        : turn != 1))) throw Invalid();
                SetTurn(new(player, turn, seq, payload.Bool("jump"), Int(payload, "position"), "requested"));
                currentCalls.Remove(player);
                break;
            }
            case "algorithm-dispatched":
            {
                var turn = Current(payload);
                long callId = Long(payload, "callId");
                CheckNewCall(turn, callId);
                SetTurn(turn with { CallId = callId, LastSequence = seq });
                SetCall(new(turn.PlayerId, request.Participants.Single(p => p.PlayerId == turn.PlayerId).RunId,
                    callId, turn.Turn, seq, seq, "dispatched"));
                break;
            }
            case "algorithm-result":
            case "late-result":
            {
                var turn = Current(payload);
                var result = payload["result"] as JsonObject ?? throw Invalid();
                if (privateStream && ((type == "late-result") != finished || turn.State != "requested")) throw Invalid();
                if (!privateStream && result["callId"] is null && request.Options.Mode == "public-duel" && turn.PlayerId == 1)
                    break; // Historic user-visible journal intentionally omitted opponent call identity.
                var call = CurrentCall(turn, Long(result, "callId"));
                if (result.Text("gameId") != request.MatchId.ToString() || result.Text("runId") != call.RunId.ToString() ||
                    Int(result, "playerId") != call.PlayerId) throw Invalid();
                var timing = result["timings"] as JsonObject;
                SetCall(Settle(call, seq, result.Text("status"), result["instanceId"], timing?["officialCall"],
                    timing?["executionMs"], type == "late-result"));
                break;
            }
            case "algorithm-unavailable":
            case "runtime-failure":
            case "late-failure":
            {
                var turn = Current(payload);
                long callId = Long(payload, "callId");
                GameMoveCall call;
                if (turn.CallId is null)
                {
                    CheckNewCall(turn, callId, allowFinished: type == "late-failure");
                    // The runner threw before algorithm-dispatched was recorded.
                    // Keep the terminal request identity, without inventing a dispatch.
                    turn = turn with { CallId = callId, LastSequence = seq };
                    SetTurn(turn);
                    call = new(turn.PlayerId, request.Participants.Single(p => p.PlayerId == turn.PlayerId).RunId,
                        callId, turn.Turn, seq, null, type);
                }
                else call = CurrentCall(turn, callId);
                if (privateStream && ((type == "late-failure") != finished || turn.State != "requested")) throw Invalid();
                if (payload["runId"] is not null && payload.Text("runId") != call.RunId.ToString()) throw Invalid();
                SetCall(Settle(call, seq, payload.Text("status", type), payload["instanceId"], payload["officialCall"],
                    payload["officialExecutionMs"], type == "late-failure"));
                if (type != "late-failure") SetTurn(turn with { State = type == "algorithm-unavailable" ? "unavailable" : "failed", LastSequence = seq });
                break;
            }
            case "action-started":
            {
                var turn = Current(payload);
                var action = payload["action"] as JsonObject ?? throw Invalid();
                if (privateStream && (finished || turn.State != "requested" ||
                    !turn.Jump && (!currentCalls.TryGetValue(turn.PlayerId, out var call) || call.SettlementSequence is null)))
                    throw Invalid();
                if (privateStream && (Int(action, "from") != turn.Position ||
                    turn.Jump != (action.Text("type") is "jump" or "jump-failed"))) throw Invalid();
                SetTurn(turn with { State = "moving", LastSequence = seq, ActionType = action.Text("type"),
                    Destination = Int(action, "to"), StartedMs = Double(action, "startedAt") });
                break;
            }
            case "action-completed":
            {
                var turn = Current(payload);
                var action = payload["action"] as JsonObject ?? throw Invalid();
                if (privateStream && (finished || turn.State != "moving" ||
                    action.Text("type") != turn.ActionType || Int(action, "from") != turn.Position ||
                    Int(action, "to") != turn.Destination || Double(action, "startedAt") != turn.StartedMs)) throw Invalid();
                var player = (payload["game"]?["players"] as JsonArray)?.SingleOrDefault(p => p.Int("id", -1) == turn.PlayerId)
                    as JsonObject ?? throw Invalid();
                int score = Int(player, "score");
                int delta = score - scores[turn.PlayerId]; scores[turn.PlayerId] = score;
                SetTurn(turn with { State = "completed", LastSequence = seq, ActionType = action.Text("type"),
                    Destination = Int(player, "position"), ScoreAfter = score, ScoreDelta = delta,
                    StartedMs = Double(action, "startedAt"), CompletedMs = Double(entry, "timeMs") });
                break;
            }
        }
    }

    private int Player(JsonObject payload)
    {
        int player = Int(payload, "player");
        if (!scores.ContainsKey(player)) throw Invalid();
        return player;
    }
    private GameTurn Current(JsonObject payload) => currentTurns.TryGetValue(Player(payload), out var turn) &&
        turn.Turn == Int(payload, "turn") ? turn : throw Invalid();
    private GameMoveCall CurrentCall(GameTurn turn, long callId) => currentCalls.TryGetValue(turn.PlayerId, out var call) &&
        call.CallId == callId && call.Turn == turn.Turn && call.SettlementSequence is null ? call : throw Invalid();
    private void CheckNewCall(GameTurn turn, long callId, bool allowFinished = false)
    {
        if (!privateStream) return;
        if (finished && !allowFinished || turn.State != "requested" || turn.Jump || turn.CallId is not null ||
            currentCalls.ContainsKey(turn.PlayerId) || callId != lastCallIds.GetValueOrDefault(turn.PlayerId) + 1)
            throw Invalid();
        lastCallIds[turn.PlayerId] = callId;
    }
    private void SetTurn(GameTurn turn) { currentTurns[turn.PlayerId] = turn; turns[(turn.PlayerId, turn.Turn)] = turn; }
    private void SetCall(GameMoveCall call) { currentCalls[call.PlayerId] = call; calls[(call.RunId, call.CallId)] = call; }
    private void SetProgress(GameProgress value) { progress = value; progressChanged = true; }
    private static GameMoveCall Settle(GameMoveCall call, long seq, string outcome, JsonNode? instance, JsonNode? observation,
        JsonNode? executionMs, bool late)
    {
        var timing = observation?.Deserialize<OfficialCallTiming>(Protocol.JsonOptions);
        return call with
        {
            LastSequence = seq, SettlementSequence = seq, Outcome = outcome,
            InstanceId = instance is null ? null : instance.GetValue<Guid>(), Invoked = timing?.Invoked,
            ElapsedNs = timing?.ElapsedNs, ClockFrequencyHz = timing?.ClockFrequencyHz,
            ExecutionMs = executionMs?.GetValue<double>(), Late = late
        };
    }
    private static int Int(JsonObject value, string key) => value[key]?.GetValue<int>() ?? throw Invalid();
    private static long Long(JsonObject value, string key) => value[key]?.GetValue<long>() ?? throw Invalid();
    private static double Double(JsonObject value, string key) => value[key]?.GetValue<double>() ?? throw Invalid();
    private static bool Same<T>(JsonNode? value, T expected) => value is not null &&
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(value, Protocol.JsonOptions),
            JsonSerializer.SerializeToElement(expected, Protocol.JsonOptions));
    private static InvalidDataException Invalid() => new("Journal event does not match its execution or preceding events.");

    public GameRecordBatch TakeBatch()
    {
        var batch = new GameRecordBatch(entries.ToArray(), participants.Values.ToArray(), turns.Values.ToArray(),
            calls.Values.ToArray(), progressChanged ? progress : null);
        entries.Clear(); participants.Clear(); turns.Clear(); calls.Clear(); progressChanged = false;
        return batch;
    }
}

internal static class GameJournalImport
{
    public sealed record Report(int Executions, long Events, int Results, int Unfinished);

    // Source files are immutable during this explicit offline operation. The
    // existing execution-host lease excludes an active writer and does not
    // alter the journals (including any truncated tail).
    public static async Task<Report> Run(StorageSettings settings, IGameRecordStore store, CancellationToken token = default)
    {
        Directory.CreateDirectory(settings.ExecutionRoot);
        using var lease = new FileStream(Path.Combine(settings.ExecutionRoot, ".writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var directory = Path.Combine(settings.ExecutionRoot, "games");
        int games = 0, results = 0, unfinished = 0;
        long events = 0;
        if (!Directory.Exists(directory)) return new(0, 0, 0, 0);
        foreach (var game in Directory.EnumerateDirectories(directory))
        {
            token.ThrowIfCancellationRequested();
            // New executions have a separate private stream and are restored by
            // live ingestion. Importing their public projection would corrupt the cursor.
            if (File.Exists(Path.Combine(game, GameRecordIngestion.Marker))) continue;
            var path = Path.Combine(game, "request.json");
            if (!File.Exists(path)) continue;
            var request = JsonSerializer.Deserialize<ExecutionRequest>(await File.ReadAllTextAsync(path, token), Protocol.JsonOptions)
                ?? throw new InvalidDataException("Missing execution request.");
            if (!Guid.TryParse(Path.GetFileName(game), out var id) || id != request.MatchId)
                throw new InvalidDataException("Execution directory and request do not match.");
            await store.RegisterAsync(new(request, File.GetCreationTimeUtc(path)), token);
            long checkpoint = (await store.GetAsync(id, token))!.Checkpoint;
            var projection = new GameJournalProjection(request);
            var journals = Path.Combine(settings.ExecutionRoot, "journals");
            string complete = Path.Combine(journals, id + ".jsonl"), partial = Path.Combine(journals, id + ".partial.jsonl");
            var journal = File.Exists(complete) ? complete : partial;
            if (File.Exists(journal))
            {
                try
                {
                    await foreach (var line in Lines(journal, journal == complete, token))
                    {
                        projection.Add(line);
                        if (projection.Count == 256 || projection.Sequence == checkpoint)
                            await store.ApplyAsync(id, projection.TakeBatch(), token);
                    }
                    if (projection.Count > 0) await store.ApplyAsync(id, projection.TakeBatch(), token);
                }
                catch (Exception error) when (error is InvalidDataException or JsonException or InvalidOperationException or ArgumentException)
                {
                    throw new InvalidDataException($"경기 {id}의 저널 적재 실패 (마지막 읽은 순번 {projection.Sequence})." +
                        (error is InvalidDataException ? " " + error.Message : ""), error);
                }
            }
            if (projection.Sequence < checkpoint) throw new InvalidDataException($"경기 {id}의 저널이 기존 적재 순번보다 짧습니다.");
            events += projection.Sequence; games++;
            var state = await AtomicFile.Read(Path.Combine(game, "status.json"), new JsonObject());
            JsonNode? result = state["result"];
            if (result is null)
            {
                var receipt = await AtomicFile.Read(Path.Combine(journals, id + ".result.json"), new JsonObject());
                if (receipt.Count > 0 && (receipt.Int("contractVersion") != 1 || receipt.Text("matchId") != id.ToString()))
                    throw new InvalidDataException("Mismatched execution receipt.");
                result = receipt["payload"];
            }
            if (result is null) { unfinished++; continue; }
            var final = result.Deserialize<FinalExecutionResult>(Protocol.JsonOptions)
                ?? throw new InvalidDataException("Invalid execution receipt.");
            await store.StoreResultAsync(final, verify: false, token);
            results++;
        }
        return new(games, events, results, unfinished);
    }

    private static async IAsyncEnumerable<byte[]> Lines(string path, bool complete,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        using var line = new MemoryStream();
        var buffer = new byte[65536];
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) != 0)
            for (int i = 0; i < count; i++)
            {
                if (buffer[i] == 10) { yield return line.ToArray(); line.SetLength(0); }
                else
                {
                    if (line.Length >= 4 * 1024 * 1024) throw new InvalidDataException("Journal event exceeds limit.");
                    line.WriteByte(buffer[i]);
                }
            }
        if (complete && line.Length != 0) throw new InvalidDataException("Complete journal has a truncated event.");
    }
}
