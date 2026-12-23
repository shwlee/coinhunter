using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Execution.Host.Services;

// A small in-process offset index points into the existing immutable journal.
// Replay pages read only the needed frames; the whole journal is never sent
// to the viewer or loaded into browser memory.
public sealed class GameReplayReader(StorageSettings settings, IGameRecordStore games, IHostApplicationLifetime lifetime)
{
    private const int PageSize = 40;
    private const int MaxRecordBytes = 8 * 1024 * 1024; // Collector queue bound.
    private readonly SemaphoreSlim indexGate = new(1);
    private readonly object cacheGate = new();
    private readonly Dictionary<Guid, CachedIndex> cache = [];
    private readonly LinkedList<Guid> cacheOrder = [];
    private readonly record struct Pointer(long Offset, int BaseIndex, double TimeMs);
    private sealed record ReplayIndex(string Path, long Length, DateTime LastWriteUtc, Pointer[] Frames,
        ParticipantScore[] Scores);
    private sealed record CachedIndex(string Path, long Length, DateTime LastWriteUtc, Task<ReplayIndex> Build);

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

    private static async Task<ReplayIndex> BuildIndex(FileInfo file, ExecutionRequest request, CancellationToken token)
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
        await foreach (var (offset, data) in Lines(stream, token))
        {
            var entry = Entry(data);
            if (entry["seq"] is not JsonValue value || !value.TryGetValue<long>(out long seq) || seq != ++sequence)
                throw new InvalidDataException("Journal sequence discontinuity.");
            if (finished) continue;
            var next = Frame(entry, request, current);
            if (next is null) continue;
            var type = entry.Text("type");
            if (current is null)
            {
                if (type != "started") throw new InvalidDataException("Replay has no start event.");
                start = next.ServerTime;
            }
            double elapsed = next.ServerTime - start;
            if (elapsed < last || type == "started" && current is not null)
                throw new InvalidDataException("Invalid replay timeline.");
            if (type != "action-started") baseIndex = pointers.Count;
            pointers.Add(new(offset, baseIndex, elapsed));
            current = next;
            last = elapsed;
            finished = type == "finished";
        }
        file.Refresh();
        if (!finished || current is null || current.Status != "finished" || pointers.Count == 0 ||
            file.Length != length || file.LastWriteTimeUtc != written)
            throw new InvalidDataException("Replay journal has no stable terminal board.");
        return new(file.FullName, length, written, pointers.ToArray(),
            current.Players.Select(p => new ParticipantScore(p.Id, p.Score)).ToArray());
    }

    private async Task<ReplayIndex> Index(Guid id, FileInfo file, ExecutionRequest request, CancellationToken token)
    {
        Task<ReplayIndex> build;
        lock (cacheGate)
        {
            file.Refresh();
            if (!file.Exists) throw new ServiceFault(404, "경기 재생 기록을 찾을 수 없습니다.");
            if (cache.TryGetValue(id, out var existing) && existing.Path == file.FullName &&
                existing.Length == file.Length && existing.LastWriteUtc == file.LastWriteTimeUtc)
            {
                cacheOrder.Remove(id);
                cacheOrder.AddLast(id);
                build = existing.Build;
            }
            else
            {
                cache.Remove(id);
                cacheOrder.Remove(id);
                while (cache.Count >= 8)
                {
                    var evict = cacheOrder.FirstOrDefault(key => cache[key].Build.IsCompleted);
                    if (evict == Guid.Empty) throw Preparing();
                    cache.Remove(evict);
                    cacheOrder.Remove(evict);
                }
                // An accepted journal may be lengthy. Build its index under
                // the host lifetime, so browser disconnects and request
                // timeouts do not repeatedly restart the scan.
                build = BuildInBackground(file, request);
                cache[id] = new(file.FullName, file.Length, file.LastWriteTimeUtc, build);
                cacheOrder.AddLast(id);
            }
        }
        try { return await build.WaitAsync(TimeSpan.FromSeconds(1), token); }
        catch (TimeoutException) { throw Preparing(); }
    }

    private async Task<ReplayIndex> BuildInBackground(FileInfo file, ExecutionRequest request)
    {
        var token = lifetime.ApplicationStopping;
        await indexGate.WaitAsync(token);
        try { return await BuildIndex(file, request, token); }
        finally { indexGate.Release(); }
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
        var root = Path.Combine(settings.ExecutionRoot, "journals");
        var path = Path.Combine(root, id + ".jsonl");
        if (!File.Exists(path)) path = Path.Combine(root, id + ".partial.jsonl");
        try
        {
            var index = await Index(id, new FileInfo(path), request, token);
            if (!index.Scores.SequenceEqual(stored.Result.Scores.OrderBy(s => s.PlayerId)))
                throw new InvalidDataException("Replay final score differs from the stored result.");
            int first = atMs.HasValue ? At(index.Frames, atMs.Value) : offset ?? 0;
            if (first >= index.Frames.Length) throw new ServiceFault(400, "재생 위치가 기록 범위를 벗어났습니다.");
            var frames = await ReadPage(index, request, first, token);
            return new(id, tournament.TournamentId, tournament.FixtureId, version, index.Frames.Length,
                index.Frames[^1].TimeMs, index.Scores, frames);
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new ServiceFault(409, "경기 기록을 검증할 수 없어 리플레이를 제공할 수 없습니다.", "replay_unavailable");
        }
    }
}
