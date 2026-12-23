using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Execution.Host.Services;

// An offset index is built from the private journal and the committed DB digests.
// Each projected frame is checked again when a page is read.
public sealed class GameReplayReader(StorageSettings settings, IGameRecordStore games, IHostApplicationLifetime lifetime,
    IConfiguration configuration)
{
    private const int PageSize = 40;
    private const int MaxRecordBytes = 8 * 1024 * 1024; // Collector queue bound.
    private readonly int buildConcurrency = Math.Max(1, configuration.GetValue("Backend:ReplayIndexBuildConcurrency", 3));
    private readonly long cacheBudget = Math.Max(1, configuration.GetValue("Backend:ReplayIndexCacheBytes", 128L * 1024 * 1024));
    private readonly object cacheGate = new();
    private readonly Dictionary<Guid, ReplayIndex> cache = [];
    private readonly Dictionary<Guid, Task<ReplayIndex>> builds = [];
    private readonly LinkedList<Guid> cacheOrder = [];
    private long cacheBytes;
    private readonly record struct Pointer(long Offset, int BaseIndex, double TimeMs, byte[] Digest);
    private sealed record ReplayIndex(string Path, long Length, DateTime LastWriteUtc, long Checkpoint, Pointer[] Frames,
        ParticipantScore[] Scores)
    {
        // Pointer storage plus its SHA-256 byte array and allocation overhead.
        public long EstimatedBytes => 512L + Frames.LongLength * 96;
        public bool Matches(FileInfo file, long checkpoint) => Path == file.FullName && Length == file.Length &&
            LastWriteUtc == file.LastWriteTimeUtc && Checkpoint == checkpoint;
    }

    private static FileStream Open(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
        65536, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private static async IAsyncEnumerable<(long Offset, byte[] Data)> Lines(FileStream stream,
        [EnumeratorCancellation] CancellationToken token)
    {
        var buffer = new byte[65536];
        using var line = new MemoryStream();
        long blockOffset = stream.Position, lineOffset = blockOffset;
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) != 0)
        {
            int start = 0;
            while (start < count)
            {
                int newline = Array.IndexOf(buffer, (byte)'\n', start, count - start);
                int end = newline < 0 ? count : newline;
                if (line.Length + end - start > MaxRecordBytes) throw new InvalidDataException("Oversized journal entry.");
                line.Write(buffer, start, end - start);
                if (newline < 0) break;
                yield return (lineOffset, line.ToArray());
                line.SetLength(0);
                lineOffset = blockOffset + newline + 1;
                start = newline + 1;
            }
            blockOffset += count;
        }
        if (line.Length != 0) throw new InvalidDataException("Incomplete journal entry.");
    }

    private static JsonObject Entry(byte[] data) => JsonNode.Parse(data) as JsonObject ??
        throw new InvalidDataException("Invalid journal entry.");

    private static SpectatorGame? Frame(JsonObject entry, ExecutionRequest request, SpectatorGame? previous)
    {
        string type = entry.Text("type");
        if (entry["payload"] is not JsonObject payload) return null;
        if (type is "started" or "action-completed" or "world-updated" or "finished")
        {
            if (type != "started" && previous is null) return null;
            return payload["game"] is JsonObject game ? SpectatorFrames.Project(game, request) : null;
        }
        return type == "action-started" && previous is not null && previous.Status != "finished"
            ? SpectatorFrames.BeginAction(previous, payload) : null;
    }

    private async Task<ReplayIndex> BuildIndex(FileInfo file, ExecutionRequest request, long checkpoint, CancellationToken token)
    {
        var length = file.Length;
        var written = file.LastWriteTimeUtc;
        var pointers = new List<Pointer>();
        int baseIndex = 0;
        double start = 0, last = 0;
        SpectatorGame? current = null;
        bool finished = false;
        long sequence = 0;
        await using var stream = Open(file.FullName);
        await using var committed = games.ReadJournalAsync(request.MatchId, token).GetAsyncEnumerator(token);
        await foreach (var (offset, data) in Lines(stream, token))
        {
            var entry = Entry(data);
            if (entry["seq"] is not JsonValue value || !value.TryGetValue<long>(out long seq) || seq != ++sequence)
                throw new InvalidDataException("Journal sequence discontinuity.");
            var digest = SHA256.HashData(data);
            if (!await committed.MoveNextAsync() || committed.Current.Sequence != seq ||
                committed.Current.EventType != entry.Text("type") ||
                !digest.AsSpan().SequenceEqual(Convert.FromHexString(committed.Current.Digest)))
                throw new InvalidDataException("Journal differs from committed game records.");
            if (finished) continue;
            var next = Frame(entry, request, current);
            if (next is null) continue;
            var type = entry.Text("type");
            if (current is null)
            {
                if (type != "started") throw new InvalidDataException("Replay has no start event.");
                int[] starts = [0, next.Columns - 1, next.Columns * (next.Rows - 1), next.Tiles.Length - 1];
                if (!next.Tiles.SequenceEqual(request.Map.Tiles) || next.Players.Any(p => p.Score != 0 || p.Turn != 0 ||
                    p.Position != starts[request.Participants.Single(participant => participant.PlayerId == p.Id).StartSlot]))
                    throw new InvalidDataException("Replay start differs from registered game.");
                start = next.ServerTime;
            }
            double elapsed = next.ServerTime - start;
            if (elapsed < last || type == "started" && current is not null)
                throw new InvalidDataException("Invalid replay timeline.");
            if (type != "action-started") baseIndex = pointers.Count;
            pointers.Add(new(offset, baseIndex, elapsed, digest));
            current = next;
            last = elapsed;
            finished = type == "finished";
        }
        file.Refresh();
        if (sequence != checkpoint || await committed.MoveNextAsync() || !finished || current is null || current.Status != "finished" || pointers.Count == 0 ||
            file.Length != length || file.LastWriteTimeUtc != written)
            throw new InvalidDataException("Replay journal has no stable terminal board.");
        return new(file.FullName, length, written, checkpoint, pointers.ToArray(),
            current.Players.Select(p => new ParticipantScore(p.Id, p.Score)).ToArray());
    }

    private void RemoveCached(Guid id)
    {
        if (cache.Remove(id, out var removed)) cacheBytes -= removed.EstimatedBytes;
        cacheOrder.Remove(id);
    }

    private async Task<ReplayIndex> Index(Guid id, FileInfo file, ExecutionRequest request, long checkpoint, CancellationToken token)
    {
        Task<ReplayIndex> build;
        lock (cacheGate)
        {
            file.Refresh();
            if (!file.Exists) throw new ServiceFault(404, "경기 재생 기록을 찾을 수 없습니다.");
            if (cache.TryGetValue(id, out var existing) && existing.Matches(file, checkpoint))
            {
                cacheOrder.Remove(id);
                cacheOrder.AddLast(id);
                return existing;
            }
            else
            {
                RemoveCached(id);
                if (!builds.TryGetValue(id, out build!))
                {
                    if (builds.Count >= buildConcurrency) throw Preparing();
                    // Shared by all viewers of this execution. Independent games can
                    // build concurrently, with no unbounded queue of background scans.
                    build = Task.Run(() => BuildInBackground(id, file, request, checkpoint));
                    builds[id] = build;
                    _ = build.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
                }
            }
        }
        try
        {
            var index = await build.WaitAsync(TimeSpan.FromSeconds(1), token);
            file.Refresh();
            if (!file.Exists || !index.Matches(file, checkpoint)) throw Preparing();
            return index;
        }
        catch (TimeoutException) { throw Preparing(); }
    }

    private async Task<ReplayIndex> BuildInBackground(Guid id, FileInfo file, ExecutionRequest request, long checkpoint)
    {
        try
        {
            var index = await BuildIndex(file, request, checkpoint, lifetime.ApplicationStopping);
            lock (cacheGate)
            {
                RemoveCached(id);
                while (cacheOrder.First is { } oldest && cacheBytes + index.EstimatedBytes > cacheBudget)
                    RemoveCached(oldest.Value);
                // Keep a single large index usable even when it exceeds the configured budget.
                cache[id] = index;
                cacheOrder.AddLast(id);
                cacheBytes += index.EstimatedBytes;
            }
            return index;
        }
        finally
        {
            // A failed scan is never retained. A later request can recover after
            // a transient file or DB failure, even when file metadata is unchanged.
            lock (cacheGate) builds.Remove(id);
        }
    }

    private static ServiceFault Preparing() => new(503, "리플레이 기록을 준비하고 있습니다.", "replay_preparing");

    private static int At(Pointer[] frames, double timeMs)
    {
        int low = 0, high = frames.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (frames[middle].TimeMs <= timeMs) low = middle + 1;
            else high = middle;
        }
        return Math.Max(0, low - 1);
    }

    private static async Task<SpectatorReplayFrame[]> ReadPage(ReplayIndex index, ExecutionRequest request, int first, CancellationToken token)
    {
        var pointers = index.Frames;
        int end = Math.Min(pointers.Length, first + PageSize);
        int cursor = pointers[first].BaseIndex;
        var frames = new List<SpectatorReplayFrame>();
        SpectatorGame? current = null;
        await using var stream = Open(index.Path);
        stream.Seek(pointers[cursor].Offset, SeekOrigin.Begin);
        await foreach (var (offset, data) in Lines(stream, token))
        {
            if (offset != pointers[cursor].Offset) continue;
            if (!SHA256.HashData(data).AsSpan().SequenceEqual(pointers[cursor].Digest))
                throw new InvalidDataException("Replay frame differs from committed game records.");
            var entry = Entry(data);
            // A seek begins at a full board, including a settled snapshot in
            // the middle of the game, then applies recorded action starts.
            current = cursor == pointers[first].BaseIndex && entry["payload"]?["game"] is JsonObject initial
                ? SpectatorFrames.Project(initial, request) : Frame(entry, request, current);
            if (current is null) throw new InvalidDataException("Replay index does not match the journal.");
            if (cursor >= first) frames.Add(new(cursor, pointers[cursor].TimeMs, current));
            if (++cursor == end) break;
        }
        var file = new FileInfo(index.Path);
        if (frames.Count != end - first || file.Length != index.Length || file.LastWriteTimeUtc != index.LastWriteUtc)
            throw new InvalidDataException("Replay journal changed.");
        return frames.ToArray();
    }

    public async Task<ReplayPage> Read(Guid id, int version, int? offset, double? atMs, CancellationToken token)
    {
        if (version < 1 || offset < 0 || atMs is { } time && (!double.IsFinite(time) || time < 0) ||
            offset.HasValue && atMs.HasValue) throw new ServiceFault(400, "재생 위치를 확인하세요.");
        var record = await games.GetAsync(id, token) ?? throw new ServiceFault(404, "실행 기록을 찾을 수 없습니다.");
        var request = record.Registration.Request;
        if (request.Tournament is not { Purpose: "official" } tournament) throw new ServiceFault(404, "공식 경기를 찾을 수 없습니다.");
        var stored = await games.ResultAsync(id, version, token);
        if (stored?.Result.Outcome != "finished" || stored.Result.MatchId != id || stored.Result.ResultVersion != version ||
            request.MatchId != id || record.Progress.StartedEventMs is null ||
            !(stored.Verification == "verified" || stored.Ingestion?.ScoreVerified == true || record.Ingestion?.ScoreVerified == true))
            throw new ServiceFault(409, "완료된 공식 경기 기록이 필요합니다.");
        var root = Path.Combine(settings.ExecutionRoot, GameRecordIngestion.JournalDirectory);
        var path = Path.Combine(root, id + ".jsonl");
        if (!File.Exists(path)) path = Path.Combine(root, id + ".partial.jsonl");
        try
        {
            var index = await Index(id, new FileInfo(path), request, record.Checkpoint, token);
            if (!index.Scores.SequenceEqual(stored.Result.Scores.OrderBy(s => s.PlayerId)))
                throw new InvalidDataException("Replay final score differs from the stored result.");
            int first = atMs.HasValue ? At(index.Frames, atMs.Value) : offset ?? 0;
            if (first >= index.Frames.Length) throw new ServiceFault(400, "재생 위치가 기록 범위를 벗어났습니다.");
            var frames = await ReadPage(index, request, first, token);
            return new(id, tournament.TournamentId, tournament.FixtureId, version, index.Frames.Length,
                index.Frames[^1].TimeMs, index.Scores, frames);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or FormatException)
        {
            throw new ServiceFault(409, "경기 기록을 검증할 수 없어 리플레이를 제공할 수 없습니다.", "replay_unavailable");
        }
    }
}
