using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Execution.Host.Services;

// The engine writes durable files; this service alone talks to the game DB.
// A retry retains the exact batch until its transaction is acknowledged.
public sealed class GameRecordIngestion(StorageSettings settings, IGameRecordStore store,
    ILogger<GameRecordIngestion> logger) : BackgroundService
{
    internal const string JournalDirectory = "private-journals";
    internal const string Marker = "game-record-v1.json";
    internal const string StateFile = "game-ingestion.json";
    private readonly ConcurrentDictionary<Guid, Work> pending = new();
    private readonly ConcurrentDictionary<Guid, GameIngestionState> states = new();
    private readonly ConcurrentDictionary<Guid, GameIngestionState> quarantineReports = new();
    private long visitSequence;

    private sealed class Work(GameRegistration registration)
    {
        public GameRegistration Registration { get; } = registration;
        public GameJournalProjection Projection { get; } = new(registration.Request, privateStream: true);
        public long Watermark;
        public FinalExecutionResult? Terminal;
        public bool Registered;
        public bool LocalStateRead;
        public bool Recovered;
        public long LastVisited;
        public GameRecordHeader? Header;
        public bool InitialChecked;
        public long ReplayThrough;
        public long Offset;
        public GameRecordBatch? Batch;
        public JournalRecovery.Recovery? Recovery;
        public PrivateGameReceipt? Receipt;
        public DateTimeOffset RetryAt;
        public GameIngestionState? Report;
        public bool Halted;
        public string? VerificationError;
    }

    internal void Track(ExecutionRequest request, DateTimeOffset createdAt, JsonObject? terminal = null) =>
        pending.TryAdd(request.MatchId, new(new(request, createdAt))
        {
            Recovered = terminal is not null,
            Terminal = terminal?.Deserialize<FinalExecutionResult>(Protocol.JsonOptions)
        });

    internal void Durable(Guid id, long sequence)
    {
        if (!pending.TryGetValue(id, out var work)) return;
        long previous;
        do { previous = Interlocked.Read(ref work.Watermark); if (sequence <= previous) return; }
        while (Interlocked.CompareExchange(ref work.Watermark, sequence, previous) != previous);
    }

    internal void Terminal(Guid id, JsonObject result)
    {
        if (pending.TryGetValue(id, out var work))
            Volatile.Write(ref work.Terminal, result.Deserialize<FinalExecutionResult>(Protocol.JsonOptions));
    }

    internal Task<GameRecordHeader?> FindGame(Guid id, CancellationToken token) => store.GetAsync(id, token);
    internal Task<Guid?> FindExecutionByRequest(Guid id, CancellationToken token) => store.FindExecutionByRequestAsync(id, token);

    public string Status(Guid id, GameIngestionState? persisted = null) =>
        CurrentState(id, persisted)?.Status ?? (pending.ContainsKey(id) ? "pending" : "idle");

    public GameIngestionState? CurrentState(Guid id, GameIngestionState? persisted = null)
    {
        if (!states.TryGetValue(id, out var state)) return persisted;
        // The local request file and the score proof committed in the game DB
        // have independent lifetimes. Retain the proof and expose the quarantine.
        if (state.ErrorCode == "request-recovery-failed" && HasCompletionProof(persisted))
            return persisted! with { ErrorCode = state.ErrorCode, Message = state.Message,
                UpdatedAt = state.UpdatedAt > persisted.UpdatedAt ? state.UpdatedAt : persisted.UpdatedAt };
        return persisted is not null && state.UpdatedAt < persisted.UpdatedAt ? persisted : state;
    }

    private static bool HasCompletionProof(GameIngestionState? state) =>
        state is { Status: "complete", Seal: not null } ||
        state is { Status: "complete" or "recording-unverified", ScoreVerified: true };

    // An integrity failure may be durable locally while its DB status write
    // is still retrying. Do not expose a notice through that small window.
    internal bool CanNotify(Guid id) => !states.TryGetValue(id, out var state) ||
        state.Status == "complete" || state.ErrorCode == "request-recovery-failed";

    internal GameStoredResult? VisibleResult(Guid id, GameStoredResult? result)
    {
        if (result is null) return null;
        var state = CurrentState(id, result.Ingestion);
        bool suppressed = result.Verification == "verified" && !CanNotify(id);
        return result with
        {
            Ingestion = state, Verification = suppressed ? "unverified" : result.Verification,
            NotificationId = suppressed ? null : result.NotificationId
        };
    }

    internal async Task Quarantine(Guid id, string code, string message)
    {
        var state = State("recording-error", code, message);
        await SaveLocalState(id, state);
        quarantineReports[id] = state;
    }

    private static GameIngestionState State(string status, string? code = null, string? message = null, GameIngestionSeal? seal = null, bool scoreVerified = false) =>
        new(status, code, message is { Length: > 500 } ? message[..500] : message, DateTimeOffset.UtcNow, seal, scoreVerified);

    private string StatePath(Guid id) => Path.Combine(settings.ExecutionRoot, "games", id.ToString(), StateFile);

    private async Task SaveLocalState(Guid id, GameIngestionState state)
    {
        states[id] = state;
        try { await AtomicFile.Json(StatePath(id), JsonSerializer.SerializeToNode(state, Protocol.JsonOptions)!); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Game {Id} local ingestion status could not be saved ({ErrorType}).", id, error.GetType().Name);
        }
    }

    private async Task PublishReport(Guid id, Work work, CancellationToken token)
    {
        if (work.Report is not { } report || !work.Registered) return;
        await store.SetIngestionAsync(id, report, token);
        work.Report = null;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            // A restart can enqueue thousands of historical executions. Keep
            // live games ahead of that backlog and rotate within each group.
            var ready = pending.Where(pair => pair.Value.RetryAt <= now)
                .OrderBy(pair => pair.Value.Recovered).ThenBy(pair => pair.Value.LastVisited).Take(32).ToArray();
            foreach (var (id, work) in ready)
            {
                work.LastVisited = ++visitSequence;
                try
                {
                    if (work.Halted)
                    {
                        await PublishReport(id, work, stoppingToken);
                        pending.TryRemove(id, out _);
                    }
                    else if (await Advance(id, work, stoppingToken)) pending.TryRemove(id, out _);
                }
                catch (Exception error) when (error is InvalidDataException or JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException ||
                    error is ServiceFault { Status: < 500 })
                {
                    if (work.Halted)
                    {
                        // The local quarantine report remains available if the
                        // conflicting/missing database row cannot accept it.
                        pending.TryRemove(id, out _);
                        continue;
                    }
                    work.Halted = true;
                    work.Report = State("recording-error", "journal-integrity", error is InvalidDataException ? error.Message : error.GetType().Name);
                    await SaveLocalState(id, work.Report);
                    // Even a permanently invalid journal must leave an auditable
                    // database state. Retry that small write independently.
                    if (!work.Registered) pending.TryRemove(id, out _);
                    else work.RetryAt = DateTimeOffset.UtcNow.AddMilliseconds(200);
                    logger.LogError("Game {Id} journal integrity or result verification failed: {Reason}.", id,
                        error is InvalidDataException ? error.Message : error.GetType().Name);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ServiceFault)
                {
                    if (!work.Halted)
                    {
                        work.Report = State("retrying", "storage-unavailable", error.GetType().Name);
                        await SaveLocalState(id, work.Report);
                    }
                    work.RetryAt = DateTimeOffset.UtcNow.AddSeconds(2);
                    logger.LogWarning("Game {Id} record ingestion will retry ({ErrorType}).", id, error.GetType().Name);
                    if (error is ServiceFault { Status: >= 500 }) break;
                }
            }
            // A missing/corrupt request cannot be registered safely. If its DB
            // row is known, persist the quarantine there too; a sealed result
            // remains valid independently of its archived request file.
            foreach (var (id, report) in quarantineReports.Take(4))
            {
                try
                {
                    var header = await store.GetAsync(id, stoppingToken);
                    if (header is not null && !HasCompletionProof(header.Ingestion))
                        await store.SetIngestionAsync(id, report, stoppingToken);
                    quarantineReports.TryRemove(id, out _);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ServiceFault)
                {
                    logger.LogWarning("Game {Id} quarantine status will retry ({ErrorType}).", id, error.GetType().Name);
                    break;
                }
                catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
                {
                    logger.LogError("Game {Id} quarantine status retained locally ({ErrorType}).", id, error.GetType().Name);
                    quarantineReports.TryRemove(id, out _);
                }
            }
            await Task.Delay(200, stoppingToken);
        }
    }

    private string Journal(Guid id, string suffix) => Path.Combine(settings.ExecutionRoot, JournalDirectory, id + suffix);

    private async Task<bool> Advance(Guid id, Work work, CancellationToken token)
    {
        if (!work.LocalStateRead)
        {
            try
            {
                var document = await AtomicFile.Read(StatePath(id), new JsonObject());
                if (document.Count > 0 && document.Deserialize<GameIngestionState>(Protocol.JsonOptions) is { } local)
                    states.TryAdd(id, local);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
            {
                logger.LogWarning("Game {Id} local ingestion status unavailable ({ErrorType}).", id, error.GetType().Name);
            }
            work.LocalStateRead = true;
        }
        if (!work.Registered)
        {
            await store.RegisterAsync(work.Registration, token);
            work.Header = await store.GetAsync(id, token) ?? throw new InvalidDataException("Game registration is missing.");
            work.ReplayThrough = work.Header.Checkpoint;
            work.Registered = true;
        }

        var terminal = Volatile.Read(ref work.Terminal);
        if (!work.InitialChecked)
        {
            if (terminal is not null && await AlreadyFinalized(id, work.Header!, terminal, token))
            {
                states[id] = work.Header!.Ingestion!;
                return true;
            }
            // Legacy verified rows are revalidated once under the strict
            // projection. Hide their earlier notification until that succeeds.
            var initial = State("pending");
            await store.SetIngestionAsync(id, initial, token);
            states[id] = initial;
            work.InitialChecked = true;
        }
        bool retryReported = work.Report?.Status == "retrying";
        await PublishReport(id, work, token);
        if (retryReported || states.TryGetValue(id, out var active) && active.Status == "retrying")
        {
            var state = State("pending");
            await store.SetIngestionAsync(id, state, token);
            await SaveLocalState(id, state);
        }
        if (terminal is not null && work.Recovery is null)
        {
            // The manager signals terminal only after the OS resource group is
            // released. No writer remains; sync and validate the recoverable prefix.
            var recovery = await JournalRecovery.Scan(settings.ExecutionRoot, id, JournalDirectory);
            var sequence = recovery.Recording["durableThroughSeq"]!.GetValue<long>();
            if (sequence < Interlocked.Read(ref work.Watermark) || sequence < work.ReplayThrough)
                throw new InvalidDataException("Recovered journal is shorter than its acknowledged watermark.");
            Interlocked.Exchange(ref work.Watermark, sequence);
            var receipt = await PrivateGameReceipt.Read(settings.ExecutionRoot, work.Registration.Request, token);
            if (receipt is not null)
            {
                var candidate = receipt.Result;
                if (candidate.Recording.DurableThroughSeq > sequence ||
                    candidate.Recording.Status == "complete" && (candidate.Recording.DurableThroughSeq != sequence ||
                    recovery.Recording.Text("status") != "complete"))
                    throw new InvalidDataException("Private receipt and journal disagree.");
                if (PrivateGameReceipt.SameScore(candidate, terminal) || PrivateGameReceipt.RecoveryFailure(terminal))
                {
                    work.Receipt = receipt;
                    if (candidate.Outcome == "finished" && candidate.Recording.Status == "complete" &&
                        !MatchesFinishedEvent(candidate, recovery.Finished))
                        work.VerificationError = "Private receipt and final journal event disagree.";
                }
                else if (!PrivateGameReceipt.ManagerOverride(terminal))
                    work.VerificationError = "Private receipt and manager terminal result disagree.";
            }
            work.Recovery = recovery;
        }

        if (work.Batch is { } pendingBatch)
        {
            await store.ApplyAsync(id, pendingBatch, token);
            work.Batch = null;
        }

        long watermark = Interlocked.Read(ref work.Watermark);
        if (work.Projection.Sequence < watermark)
        {
            long boundary = work.Projection.Sequence < work.ReplayThrough ? Math.Min(watermark, work.ReplayThrough) : watermark;
            int count = (int)Math.Min(256, boundary - work.Projection.Sequence);
            var lines = await ReadBatch(id, work.Offset, count, token);
            foreach (var line in lines)
            {
                work.Projection.Add(line);
                work.Offset += line.Length + 1;
            }
            work.Batch = work.Projection.TakeBatch();
            await store.ApplyAsync(id, work.Batch, token);
            work.Batch = null;
        }
        if (terminal is null || work.Projection.Sequence != Interlocked.Read(ref work.Watermark)) return false;

        var result = work.Receipt?.Result;
        bool verify = work.VerificationError is null && result is { Outcome: "finished", Recording.Status: "complete" };
        if (result is null)
        {
            var recording = work.Recovery!.Recording.Deserialize<RecordingReference>(Protocol.JsonOptions)!;
            // Missing receipt or failure overriding an engine result: retain scores
            // accepted by the manager, but never issue a verified notification.
            var recovered = work.VerificationError is null && (PrivateGameReceipt.RecoveryFailure(terminal) || terminal.Outcome == "finished")
                ? PrivateGameReceipt.RecoverScore(work.Registration.Request, work.Recovery) : null;
            if (recovered is not null && (PrivateGameReceipt.SameScore(recovered, terminal) || PrivateGameReceipt.RecoveryFailure(terminal)))
                result = recovered;
            else
                result = terminal with { Recording = recording with { ReceiptStatus = terminal.Outcome == "finished" ? "recovered-score" : "missing" },
                    OfficialTiming = null };
            if (result.Outcome == "finished") work.VerificationError ??= "Private completion receipt is missing.";
        }
        if ((verify || result.Outcome == "finished" && result.Recording.ReceiptStatus == "recovered-score") && work.Header?.Result is { } previous)
        {
            if (previous.Verification == "imported" && (PrivateGameReceipt.RecoveryFailure(previous.Result) ||
                verify && previous.Result.Recording.ReceiptStatus == "recovered-score" && PrivateGameReceipt.SameScore(previous.Result, result)))
                result = result with { ResultVersion = previous.Result.ResultVersion + 1 };
            else if (previous.Result.ResultVersion > 1 && PrivateGameReceipt.SameScore(previous.Result, result))
                result = result with { ResultVersion = previous.Result.ResultVersion };
        }
        var finalState = FinalState(id, work, result);
        try { await store.StoreResultAsync(result, verify, token, finalState); }
        catch (InvalidDataException error) when (verify)
        {
            // Preserve a valid, immutable receipt for diagnosis even when its
            // totals cannot be certified. An unverified result has no outbox row.
            work.VerificationError = error.Message;
            finalState = FinalState(id, work, result);
            await store.StoreResultAsync(result, false, token, finalState);
            logger.LogWarning("Game {Id} result verification failed: {Reason}", id, error.Message);
        }
        await SaveLocalState(id, finalState);
        if (finalState.Status == "recording-unverified")
            logger.LogWarning("Game {Id} has an unverified recording.", id);
        return true;
    }

    private GameIngestionState FinalState(Guid id, Work work, FinalExecutionResult result)
    {
        bool scoreVerified = result.Outcome == "finished" && result.Recording.DurableThroughSeq == work.Projection.Sequence &&
            ScoreMatchesFinishedEvent(result, work.Recovery?.Finished);
        if (work.VerificationError is not null || result.Recording.Status != "complete" || work.Receipt is null)
            return State("recording-unverified", "recording-unverified", work.VerificationError ?? "Incomplete private recording.", scoreVerified: scoreVerified);
        var file = new FileInfo(Journal(id, ".jsonl"));
        if (!file.Exists || file.Length != work.Offset)
            throw new InvalidDataException("Completed private journal changed during ingestion.");
        return State("complete", seal: new(result.Recording.DurableThroughSeq, work.Receipt.Digest, file.Length, file.LastWriteTimeUtc), scoreVerified: scoreVerified);
    }

    private async Task<bool> AlreadyFinalized(Guid id, GameRecordHeader header, FinalExecutionResult terminal, CancellationToken token)
    {
        if (header.Ingestion is not { Status: "complete", Seal: { } seal } || header.Result is not { } stored ||
            header.Checkpoint != seal.Sequence || stored.Result.Recording.Status != "complete" ||
            stored.Result.Recording.DurableThroughSeq != seal.Sequence ||
            !PrivateGameReceipt.SameScore(stored.Result, terminal) && !PrivateGameReceipt.RecoveryFailure(terminal))
            return false;
        var file = new FileInfo(Journal(id, ".jsonl"));
        if (File.Exists(Journal(id, ".partial.jsonl")) ||
            file.Exists && (file.Length != seal.JournalBytes || file.LastWriteTimeUtc != seal.JournalWriteTime.UtcDateTime))
            return false;
        var receipt = await PrivateGameReceipt.Read(settings.ExecutionRoot, header.Registration.Request, token);
        // The DB has the immutable, previously verified result. Archived local
        // files need not be restored merely to replay an already committed game.
        return receipt is null || receipt.Digest == seal.ReceiptDigest &&
            JsonElement.DeepEquals(JsonSerializer.SerializeToElement(stored.Result, Protocol.JsonOptions),
                JsonSerializer.SerializeToElement(receipt.Result with { ResultVersion = stored.Result.ResultVersion }, Protocol.JsonOptions));
    }

    private static bool MatchesFinishedEvent(FinalExecutionResult receipt, JsonObject? finished)
    {
        if (!ScoreMatchesFinishedEvent(receipt, finished) ||
            finished?["officialTiming"]?.Deserialize<ParticipantOfficialTiming[]>(Protocol.JsonOptions) is not { } timings ||
            receipt.OfficialTiming is null || !timings.SequenceEqual(receipt.OfficialTiming))
            return false;
        return true;
    }

    private static bool ScoreMatchesFinishedEvent(FinalExecutionResult receipt, JsonObject? finished)
    {
        if (finished?["game"]?["players"] is not JsonArray players ||
            finished["game"].Text("status") != "finished" || finished.Text("reason") != "coins-collected")
            return false;
        var scores = players.Select(p => new ParticipantScore(p.Int("id", -1), p.Int("score", -1)));
        return scores.SequenceEqual(receipt.Scores);
    }

    private async Task<List<byte[]>> ReadBatch(Guid id, long offset, int count, CancellationToken token)
    {
        // The collector can rename a complete journal while it is being read.
        // Retry a failed open on the next pass without advancing the cursor.
        string complete = Journal(id, ".jsonl");
        string path = File.Exists(complete) ? complete : Journal(id, ".partial.jsonl");
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous);
        stream.Position = offset;
        var lines = new List<byte[]>(count);
        using var line = new MemoryStream();
        var buffer = new byte[65536];
        long bytes = 0;
        while (lines.Count < count)
        {
            int read = await stream.ReadAsync(buffer, token);
            if (read == 0) throw new InvalidDataException("Durable journal watermark exceeds available records.");
            for (int i = 0; i < read && lines.Count < count; i++)
            {
                if (buffer[i] == 10)
                {
                    lines.Add(line.ToArray());
                    bytes += line.Length + 1;
                    line.SetLength(0);
                    if (bytes >= 4 * 1024 * 1024) return lines;
                }
                else
                {
                    if (line.Length >= 4 * 1024 * 1024) throw new InvalidDataException("Journal event exceeds limit.");
                    line.WriteByte(buffer[i]);
                }
            }
        }
        return lines;
    }
}
