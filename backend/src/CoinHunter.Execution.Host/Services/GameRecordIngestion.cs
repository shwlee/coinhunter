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
    private readonly ConcurrentDictionary<Guid, Work> pending = new();
    private readonly ConcurrentDictionary<Guid, string> errors = new();

    private sealed class Work(GameRegistration registration)
    {
        public GameRegistration Registration { get; } = registration;
        public GameJournalProjection Projection { get; } = new(registration.Request, privateStream: true);
        public long Watermark;
        public FinalExecutionResult? Terminal;
        public bool Registered;
        public long ReplayThrough;
        public long Offset;
        public GameRecordBatch? Batch;
        public JournalRecovery.Recovery? Recovery;
        public FinalExecutionResult? Receipt;
        public DateTimeOffset RetryAt;
        public bool VerificationFailed;
    }

    internal void Track(ExecutionRequest request, DateTimeOffset createdAt) =>
        pending.TryAdd(request.MatchId, new(new(request, createdAt)));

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

    public string Status(Guid id) => errors.TryGetValue(id, out var status) ? status :
        pending.ContainsKey(id) ? "pending" : "idle";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            foreach (var (id, work) in pending)
            {
                if (work.RetryAt > DateTimeOffset.UtcNow) continue;
                try
                {
                    if (await Advance(id, work, stoppingToken)) pending.TryRemove(id, out _);
                    if (!work.VerificationFailed) errors.TryRemove(id, out _);
                }
                catch (Exception error) when (error is InvalidDataException or JsonException or InvalidOperationException or ArgumentException or FormatException or OverflowException ||
                    error is ServiceFault { Status: < 500 })
                {
                    errors[id] = "recording-error";
                    pending.TryRemove(id, out _);
                    logger.LogError("Game {Id} journal integrity or result verification failed: {Reason}.", id,
                        error is InvalidDataException ? error.Message : error.GetType().Name);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ServiceFault)
                {
                    errors[id] = "retrying";
                    work.RetryAt = DateTimeOffset.UtcNow.AddSeconds(2);
                    logger.LogWarning("Game {Id} record ingestion will retry ({ErrorType}).", id, error.GetType().Name);
                }
            }
            await Task.Delay(200, stoppingToken);
        }
    }

    private string Journal(Guid id, string suffix) => Path.Combine(settings.ExecutionRoot, JournalDirectory, id + suffix);

    private async Task<bool> Advance(Guid id, Work work, CancellationToken token)
    {
        if (!work.Registered)
        {
            await store.RegisterAsync(work.Registration, token);
            work.ReplayThrough = (await store.GetAsync(id, token))!.Checkpoint;
            work.Registered = true;
        }

        var terminal = Volatile.Read(ref work.Terminal);
        if (terminal is not null && work.Recovery is null)
        {
            // The manager signals terminal only after the OS resource group is
            // released. No writer remains; sync and validate the recoverable prefix.
            var recovery = await JournalRecovery.Scan(settings.ExecutionRoot, id, JournalDirectory);
            var sequence = recovery.Recording["durableThroughSeq"]!.GetValue<long>();
            if (sequence < Interlocked.Read(ref work.Watermark) || sequence < work.ReplayThrough)
                throw new InvalidDataException("Recovered journal is shorter than its acknowledged watermark.");
            Interlocked.Exchange(ref work.Watermark, sequence);
            var receipt = await AtomicFile.Read(Journal(id, ".result.json"), new JsonObject());
            if (receipt.Count > 0)
            {
                if (receipt.Int("contractVersion") != Protocol.Version || receipt.Text("matchId") != id.ToString())
                    throw new InvalidDataException("Private receipt identity does not match.");
                var candidate = receipt["payload"]?.Deserialize<FinalExecutionResult>(Protocol.JsonOptions)
                    ?? throw new InvalidDataException("Missing private receipt payload.");
                ContractValidation.FinalResult(candidate, work.Registration.Request, privateTiming: true);
                if (candidate.Recording.DurableThroughSeq > sequence ||
                    candidate.Recording.Status == "complete" && (candidate.Recording.DurableThroughSeq != sequence ||
                    recovery.Recording.Text("status") != "complete"))
                    throw new InvalidDataException("Private receipt and journal disagree.");
                if (candidate.Outcome == terminal.Outcome && candidate.Reason == terminal.Reason &&
                    candidate.Scores.SequenceEqual(terminal.Scores))
                {
                    work.Receipt = candidate;
                    if (candidate.Outcome == "finished" && candidate.Recording.Status == "complete" &&
                        !MatchesFinishedEvent(candidate, recovery.Finished))
                        work.VerificationFailed = true;
                }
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

        var result = work.Receipt;
        bool verify = !work.VerificationFailed && result is { Outcome: "finished", Recording.Status: "complete" };
        if (result is null)
        {
            var recording = work.Recovery!.Recording.Deserialize<RecordingReference>(Protocol.JsonOptions)!;
            // Missing receipt or failure overriding an engine result: retain scores
            // accepted by the manager, but never issue a verified notification.
            var timing = terminal.Outcome == "finished" ?
                work.Recovery.Finished?["officialTiming"]?.Deserialize<ParticipantOfficialTiming[]>(Protocol.JsonOptions) : null;
            result = terminal with { Recording = recording with { ReceiptStatus = terminal.Outcome == "finished" ? "recovered-score" : "missing" },
                OfficialTiming = timing };
            work.VerificationFailed = terminal.Outcome == "finished";
        }
        try { await store.StoreResultAsync(result, verify, token); }
        catch (InvalidDataException error) when (verify)
        {
            // Preserve a valid, immutable receipt for diagnosis even when its
            // totals cannot be certified. An unverified result has no outbox row.
            await store.StoreResultAsync(result, false, token);
            work.VerificationFailed = true;
            logger.LogWarning("Game {Id} result verification failed: {Reason}", id, error.Message);
        }
        if (work.VerificationFailed || result.Recording.Status != "complete")
        {
            work.VerificationFailed = true;
            errors[id] = "recording-unverified";
            logger.LogWarning("Game {Id} has an unverified recording.", id);
        }
        return true;
    }

    private static bool MatchesFinishedEvent(FinalExecutionResult receipt, JsonObject? finished)
    {
        if (finished?["game"]?["players"] is not JsonArray players ||
            finished["officialTiming"]?.Deserialize<ParticipantOfficialTiming[]>(Protocol.JsonOptions) is not { } timings ||
            receipt.OfficialTiming is null || !timings.SequenceEqual(receipt.OfficialTiming))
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
