using System.Runtime.CompilerServices;
using System.Text.Json;
using CoinHunter.Contracts;

namespace CoinHunter.Infrastructure.Storage;

// Development adapter: one atomic document per execution. The PostgreSQL
// implementation uses indexed rows for deployments and high-volume records.
public sealed class FileGameRecordStore : IGameRecordStore
{
    private sealed class Document
    {
        public required GameRegistration Registration { get; init; }
        public GameProgress Progress { get; set; } = new("accepted");
        public GameParticipant[] Participants { get; set; } = [];
        public List<GameJournalEntry> Entries { get; init; } = [];
        public GameTurn[] Turns { get; set; } = [];
        public GameMoveCall[] Calls { get; set; } = [];
        public List<GameStoredResult> Results { get; init; } = [];
        public HashSet<Guid> DeliveredNotifications { get; init; } = [];
        public GameIngestionState? Ingestion { get; set; }
    }

    private readonly string root;
    private readonly FileStream lease;
    private readonly SemaphoreSlim gate = new(1);
    private Dictionary<Guid, Guid>? requestIndex;

    public FileGameRecordStore(string directory)
    {
        root = Path.GetFullPath(directory);
        Directory.CreateDirectory(root);
        lease = new FileStream(Path.Combine(root, ".writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private string PathFor(Guid id) => Path.Combine(root, id.ToString("N") + ".json");

    private async Task<Document?> Load(Guid id)
    {
        if (!File.Exists(PathFor(id))) return null;
        await using var stream = File.OpenRead(PathFor(id));
        return await JsonSerializer.DeserializeAsync<Document>(stream, Protocol.JsonOptions)
            ?? throw GameRecordValidation.Invalid("Invalid stored game record.");
    }

    private Task Save(Document document) => AtomicFile.Json(PathFor(document.Registration.Request.MatchId),
        JsonSerializer.SerializeToNode(document, Protocol.JsonOptions)!);

    private async Task<T> Locked<T>(Func<Task<T>> action, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try { return await action(); }
        finally { gate.Release(); }
    }

    private async Task<Document> Require(Guid id) => await Load(id)
        ?? throw new ServiceFault(404, "게임 DB에서 실행 기록을 찾을 수 없습니다.");

    public Task VerifyAsync(CancellationToken token = default) => Task.CompletedTask;

    private async Task<Dictionary<Guid, Guid>> Requests(CancellationToken token)
    {
        if (requestIndex is not null) return requestIndex;
        var index = new Dictionary<Guid, Guid>();
        foreach (var path in Directory.EnumerateFiles(root, "*.json"))
        {
            token.ThrowIfCancellationRequested();
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) &&
                await Load(id) is { } document && !index.TryAdd(document.Registration.Request.RequestId, id))
                throw GameRecordValidation.Invalid("Execution request identity conflict.");
        }
        return requestIndex = index;
    }

    public Task<Guid?> FindExecutionByRequestAsync(Guid requestId, CancellationToken token = default) =>
        Locked<Guid?>(async () => (await Requests(token)).TryGetValue(requestId, out var id) ? id : null, token);

    public Task RegisterAsync(GameRegistration registration, CancellationToken token = default) =>
        Locked(async () =>
        {
            GameRecordValidation.Register(registration);
            var request = registration.Request;
            if (await Load(request.MatchId) is { } existing)
            {
                if (GameRecordValidation.Fingerprint(existing.Registration.Request) != GameRecordValidation.Fingerprint(request))
                    throw GameRecordValidation.Invalid("Execution identity conflict.");
                return true;
            }
            var index = await Requests(token);
            if (index.ContainsKey(request.RequestId)) throw GameRecordValidation.Invalid("Execution request identity conflict.");
            await Save(new Document
            {
                Registration = registration, Participants = request.Participants.Select(p => new GameParticipant(p)).ToArray()
            });
            index.Add(request.RequestId, request.MatchId);
            return true;
        }, token);

    public Task<GameRecordHeader?> GetAsync(Guid executionId, CancellationToken token = default) => Locked(async () =>
    {
        var document = await Load(executionId);
        return document is null ? null : new GameRecordHeader(document.Registration, document.Progress,
            document.Participants, document.Entries.LastOrDefault()?.Sequence ?? 0,
            GameRecordValidation.WithIngestion(document.Results.MaxBy(r => r.Result.ResultVersion), document.Ingestion), document.Ingestion);
    }, token);

    public Task<GameRecordSummary[]> ListAsync(string? state, int offset = 0, int limit = 100, CancellationToken token = default)
    {
        GameRecordValidation.ListPage(state, offset, limit);
        return Locked(async () =>
        {
            var summaries = new List<GameRecordSummary>();
            foreach (var path in Directory.EnumerateFiles(root, "*.json"))
            {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) continue;
                var document = await Load(id);
                if (document is null || state is not null && document.Progress.State != state) continue;
                summaries.Add(new(id, document.Registration.CreatedAt, document.Progress.State,
                    document.Registration.Request.Map.Id, document.Entries.LastOrDefault()?.Sequence ?? 0,
                    GameRecordValidation.EffectiveVerification(document.Results.MaxBy(r => r.Result.ResultVersion)?.Verification, document.Ingestion),
                    document.Ingestion));
            }
            return summaries.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.ExecutionId)
                .Skip(offset).Take(limit).ToArray();
        }, token);
    }

    public Task ApplyAsync(Guid executionId, GameRecordBatch batch, CancellationToken token = default) =>
        Locked(async () =>
        {
            var document = await Require(executionId);
            GameRecordValidation.Batch(document.Registration.Request, batch);
            if (GameRecordValidation.AlreadyApplied(document.Entries.LastOrDefault()?.Sequence ?? 0, batch))
            {
                foreach (var entry in batch.Entries)
                    if (document.Entries[checked((int)entry.Sequence - 1)] != entry)
                        throw GameRecordValidation.Invalid("Journal replay conflicts with stored events.");
                return true;
            }
            if (document.Results.Any(r => r.Verification == "verified"))
                throw GameRecordValidation.Invalid("Verified result already finalized.");
            var participants = document.Participants.ToDictionary(p => p.Participant.PlayerId);
            foreach (var participant in batch.Participants) participants[participant.Participant.PlayerId] = participant;
            document.Participants = participants.Values.OrderBy(p => p.Participant.PlayerId).ToArray();
            var turns = document.Turns.ToDictionary(t => (t.PlayerId, t.Turn));
            foreach (var turn in batch.Turns)
            {
                if (turns.TryGetValue((turn.PlayerId, turn.Turn), out var previous))
                    GameRecordValidation.TurnUpdate(previous, turn);
                turns[(turn.PlayerId, turn.Turn)] = turn;
            }
            var calls = document.Calls.ToDictionary(c => (c.RunId, c.CallId));
            foreach (var call in batch.Calls)
            {
                if (!turns.TryGetValue((call.PlayerId, call.Turn), out var turn) || turn.CallId != call.CallId)
                    throw GameRecordValidation.Invalid("Call does not match stored turn.");
                if (calls.TryGetValue((call.RunId, call.CallId), out var previous))
                    GameRecordValidation.CallUpdate(previous, call);
                calls[(call.RunId, call.CallId)] = call;
            }
            document.Turns = turns.Values.OrderBy(t => t.PlayerId).ThenBy(t => t.Turn).ToArray();
            document.Calls = calls.Values.OrderBy(c => c.PlayerId).ThenBy(c => c.CallId).ToArray();
            document.Entries.AddRange(batch.Entries);
            if (batch.Progress is not null) document.Progress = batch.Progress;
            await Save(document);
            return true;
        }, token);

    public async IAsyncEnumerable<GameJournalEntry> ReadJournalAsync(Guid executionId, [EnumeratorCancellation] CancellationToken token = default)
    {
        var document = await Locked(() => Require(executionId), token);
        foreach (var entry in document.Entries)
        {
            token.ThrowIfCancellationRequested();
            yield return entry;
        }
    }

    public Task<GameTurn[]> TurnsAsync(Guid executionId, int playerId, int afterTurn = 0, int limit = 100, CancellationToken token = default)
    {
        GameRecordValidation.Page(executionId, playerId, afterTurn, limit);
        return Locked(async () => ((await Load(executionId))?.Turns ?? []).Where(t => t.PlayerId == playerId && t.Turn > afterTurn)
            .OrderBy(t => t.Turn).Take(limit).ToArray(), token);
    }

    public Task<GameMoveCall[]> CallsAsync(Guid executionId, int playerId, long afterCall = 0, int limit = 100, CancellationToken token = default)
    {
        GameRecordValidation.Page(executionId, playerId, afterCall, limit);
        return Locked(async () => ((await Load(executionId))?.Calls ?? []).Where(c => c.PlayerId == playerId && c.CallId > afterCall)
            .OrderBy(c => c.CallId).Take(limit).ToArray(), token);
    }

    public Task<GameStoredResult?> ResultAsync(Guid executionId, int version, CancellationToken token = default)
    {
        if (version <= 0) throw new ArgumentOutOfRangeException(nameof(version));
        return Locked(async () =>
        {
            var document = await Load(executionId);
            return GameRecordValidation.WithIngestion(document?.Results.SingleOrDefault(r => r.Result.ResultVersion == version), document?.Ingestion);
        }, token);
    }

    public Task<GameStoredResult> StoreResultAsync(FinalExecutionResult result, bool verify, CancellationToken token = default, GameIngestionState? ingestion = null) =>
        Locked(async () =>
        {
            var document = await Require(result.MatchId);
            var totals = (verify ? document.Calls : []).GroupBy(c => c.PlayerId).ToDictionary(g => g.Key, g =>
                ((long)g.Count(c => c.Invoked == true), (long)g.Count(c => c.ElapsedNs is not null),
                 (long)g.Count(c => c.Invoked is null), g.Sum(c => c.ElapsedNs ?? 0)));
            var scores = document.Turns.Where(t => t.ScoreAfter.HasValue).GroupBy(t => t.PlayerId)
                .ToDictionary(g => g.Key, g => g.MaxBy(t => t.Turn)!.ScoreAfter!.Value);
            GameRecordValidation.VerifyResult(document.Registration.Request, result,
                document.Entries.LastOrDefault()?.Sequence ?? 0, totals, scores, verify, ingestion?.ScoreVerified == true);
            ingestion = GameRecordValidation.ResultIngestion(verify, ingestion);
            if (ingestion is not null) GameRecordValidation.Ingestion(ingestion);
            var existing = document.Results.SingleOrDefault(r => r.Result.ResultVersion == result.ResultVersion);
            if (existing is null) GameRecordValidation.NewResultVersion(document.Results.MaxBy(r => r.Result.ResultVersion), result, verify);
            if (existing is not null)
            {
                if (!GameRecordValidation.Same(existing.Result, result)) throw GameRecordValidation.Invalid("Result version conflict.");
                if (!verify || existing.Verification == "verified")
                {
                    if (ingestion is not null) { document.Ingestion = ingestion; await Save(document); }
                    return GameRecordValidation.WithIngestion(existing, document.Ingestion)!;
                }
            }
            var stored = new GameStoredResult(result, verify ? "verified" : "imported",
                existing?.FinalizedAt ?? DateTimeOffset.UtcNow, verify ? Guid.NewGuid() : null);
            if (existing is not null) document.Results.Remove(existing);
            document.Results.Add(stored);
            document.Progress = document.Progress with { State = result.Outcome };
            if (ingestion is not null) document.Ingestion = ingestion;
            await Save(document);
            return GameRecordValidation.WithIngestion(stored, document.Ingestion)!;
        }, token);

    public Task SetIngestionAsync(Guid executionId, GameIngestionState ingestion, CancellationToken token = default) =>
        Locked(async () =>
        {
            GameRecordValidation.Ingestion(ingestion);
            var document = await Require(executionId);
            document.Ingestion = ingestion;
            await Save(document);
            return true;
        }, token);

    public Task<GameResultNotification[]> PendingNotificationsAsync(int limit = 100, CancellationToken token = default, bool tournamentOnly = false)
    {
        GameRecordValidation.ListPage(null, 0, limit);
        return Locked(async () =>
        {
            var notifications = new List<GameResultNotification>();
            foreach (var path in Directory.EnumerateFiles(root, "*.json"))
            {
                token.ThrowIfCancellationRequested();
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) continue;
                var document = await Load(id);
                if (document?.Ingestion?.Status != "complete" || tournamentOnly && document.Registration.Request.Tournament is null) continue;
                foreach (var result in document.Results)
                    if (result.Verification == "verified" && result.NotificationId is { } notice && !document.DeliveredNotifications.Contains(notice))
                        notifications.Add(new(notice, id, result.Result.ResultVersion, result.FinalizedAt));
            }
            return notifications.OrderBy(n => n.CreatedAt).ThenBy(n => n.NotificationId).Take(limit).ToArray();
        }, token);
    }

    public Task AcknowledgeNotificationAsync(GameResultNotification notification, CancellationToken token = default) =>
        Locked(async () =>
        {
            var document = await Require(notification.ExecutionId);
            if (document.Ingestion?.Status != "complete" || !document.Results.Any(r => r.Result.ResultVersion == notification.ResultVersion &&
                r.Verification == "verified" && r.NotificationId == notification.NotificationId))
                throw new ServiceFault(404, "결과 통지를 찾을 수 없습니다.");
            if (document.DeliveredNotifications.Add(notification.NotificationId)) await Save(document);
            return true;
        }, token);

    public ValueTask DisposeAsync()
    {
        lease.Dispose();
        gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
