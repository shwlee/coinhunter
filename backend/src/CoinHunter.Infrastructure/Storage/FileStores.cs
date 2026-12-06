using System.Security.Cryptography;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using Microsoft.Extensions.Configuration;

namespace CoinHunter.Infrastructure.Storage;

public sealed class StorageSettings
{
    public string BackendRoot { get; }
    public string DataRoot { get; }
    public string ExchangeRoot { get; }
    public string ExecutionRoot { get; }
    public string NodeExecutable { get; }
    public StorageSettings(IConfiguration configuration)
    {
        BackendRoot = FindBackendRoot(configuration);
        DataRoot = StoragePath(configuration, "DataRoot", "operations");
        ExchangeRoot = StoragePath(configuration, "ExchangeRoot", "exchange");
        ExecutionRoot = StoragePath(configuration, "ExecutionRoot", "execution");
        NodeExecutable = configuration["Backend:NodeExecutable"] ?? "node";
        if (!File.Exists(Path.Combine(BackendRoot, "node/src/game/match.js")))
            throw new InvalidOperationException("Backend:Root must point to the backend package.");
        // Never silently take over the existing writer's files.
        var oldData = Path.GetFullPath(Path.Combine(BackendRoot, "../data"));
        if (Path.TrimEndingDirectorySeparator(DataRoot).Equals(oldData, StringComparison.OrdinalIgnoreCase) ||
            DataRoot.Equals(Path.Combine(oldData, "accounts"), StringComparison.OrdinalIgnoreCase) ||
            DataRoot.Equals(ExchangeRoot, StringComparison.OrdinalIgnoreCase) || DataRoot.Equals(ExecutionRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Use separate backend data/exchange/execution directories. Migrate offline.");
    }

    internal static string StoragePath(IConfiguration configuration, string setting, string folder)
    {
        if (configuration["Backend:" + setting] is { } configured) return Path.GetFullPath(configured);
        var legacyRoot = configuration["Backend:RepositoryRoot"];
        var data = configuration["Backend:Root"] is null && legacyRoot is not null
            ? Path.Combine(legacyRoot, "data/backend") : Path.Combine(FindBackendRoot(configuration), "data");
        return Path.GetFullPath(Path.Combine(data, folder));
    }

    private static string FindBackendRoot(IConfiguration configuration)
    {
        if (configuration["Backend:Root"] is { } package) return Path.GetFullPath(package);
        if (configuration["Backend:RepositoryRoot"] is { } repository) return Path.GetFullPath(Path.Combine(repository, "backend"));
        for (var directory = new DirectoryInfo(Directory.GetCurrentDirectory()); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "node/src/game/match.js"))) return directory.FullName;
        throw new InvalidOperationException("Backend:Root must point to the backend package.");
    }
}

public static class AtomicFile
{
    public static async Task Json(string path, JsonNode value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                await System.Text.Json.JsonSerializer.SerializeAsync(stream, value);
                await stream.FlushAsync();
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }

    public static async Task<JsonObject> Read(string path, JsonObject fallback)
    {
        if (!File.Exists(path)) return fallback;
        await using var stream = File.OpenRead(path);
        return await JsonNode.ParseAsync(stream) as JsonObject ?? throw new InvalidDataException("Invalid stored document.");
    }
}

// A process-lifetime exclusive lease prevents another .NET host/maintenance command writing concurrently.
// Readers never mutate cached documents; every operation uses the same serialized unit of work.
public sealed class FileAccountStore : IAccountStore, IDisposable
{
    private readonly string path;
    private readonly SemaphoreSlim gate = new(1);
    private readonly FileStorageLease lease;
    public FileAccountStore(StorageSettings settings)
    {
        path = Path.Combine(settings.DataRoot, "accounts/store.json");
        lease = new FileStorageLease(settings);
    }
    private static JsonObject Empty() => new() { ["users"] = new JsonArray(), ["identities"] = new JsonArray(), ["algorithms"] = new JsonArray(), ["history"] = new JsonArray(), ["matches"] = new JsonArray() };
    public async Task<T> Read<T>(Func<JsonObject, T> read)
    {
        await gate.WaitAsync();
        try { return read(await AtomicFile.Read(path, Empty())); }
        finally { gate.Release(); }
    }
    public async Task<T> Change<T>(Func<JsonObject, Task<T>> change)
    {
        await gate.WaitAsync();
        try
        {
            var data = await AtomicFile.Read(path, Empty());
            var result = await change(data);
            await AtomicFile.Json(path, data);
            return result;
        }
        finally { gate.Release(); }
    }
    public void Dispose() { lease.Dispose(); gate.Dispose(); }
}

// Operations hosts and offline maintenance share a lease over their file volume.
internal sealed class FileStorageLease : IDisposable
{
    private readonly FileStream lease;

    public FileStorageLease(StorageSettings settings)
    {
        Directory.CreateDirectory(settings.DataRoot);
        if (File.Exists(Path.Combine(settings.DataRoot, ".migration.in-progress")))
            throw new InvalidOperationException("Incomplete migration. Restore the coordinated backup before starting.");
        lease = new FileStream(Path.Combine(settings.DataRoot, ".writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public void Dispose() => lease.Dispose();
}

public sealed class FileSourceStore(string root, bool preserveLanguageExtension = false) : ISourceStore
{
    public string Root { get; } = Path.GetFullPath(root);
    public string PathFor(Guid key, string language = "javascript")
    {
        if (key == Guid.Empty) throw new ServiceFault(400, "잘못된 코드 참조입니다.");
        return Path.Combine(Root, key.ToString("D") + (preserveLanguageExtension && language == "csharp" ? ".cs" : ".js"));
    }
    public string ResolvePath(Guid key, string language = "javascript")
    {
        var path = PathFor(key, language);
        // Older persistent stores named C# originals and history snapshots with a .js suffix.
        return preserveLanguageExtension && language == "csharp" && !File.Exists(path) ? PathFor(key) : path;
    }
    public Task<SourceReference> Put(Stream input, CancellationToken cancellationToken = default, string language = "javascript") =>
        PutReserved(input, Guid.NewGuid(), cancellationToken, language);
    // Internal lifecycle callers reserve the key in an ownership receipt before copying.
    public Task<SourceReference> PutReserved(Stream input, Guid key, CancellationToken cancellationToken = default, string language = "javascript")
    {
        var path = PathFor(key, language);
        return Write(input, key, path, path + ".tmp", cancellationToken);
    }

    public async Task<SourceReference> EnsureSnapshot(Guid key, SourceReference expected, Func<Stream> openSource, string language,
        Func<Task<bool>>? canReplaceCorruptSnapshot = null)
    {
        var path = PathFor(key, language);
        Func<Task<bool>>? authorizeReplacement = null;
        if (File.Exists(path))
        {
            var snapshot = await DescribePath(key, path);
            if (SnapshotMatches(snapshot, expected)) return snapshot;
            authorizeReplacement = canReplaceCorruptSnapshot ?? throw SnapshotMismatch();
        }

        await using var input = openSource();
        // A restart must be able to retry even if a previous process left an incomplete copy.
        var temporary = Path.Combine(Root, $".history-{key:D}-{Guid.NewGuid():N}.tmp");
        try { return await Write(input, key, path, temporary, CancellationToken.None, expected, authorizeReplacement); }
        catch (IOException) when (authorizeReplacement is null && File.Exists(path))
        {
            return VerifySnapshot(await DescribePath(key, path), expected);
        }
    }

    private async Task<SourceReference> Write(Stream input, Guid key, string path, string temporary,
        CancellationToken cancellationToken, SourceReference? expected = null, Func<Task<bool>>? authorizeReplacement = null)
    {
        Directory.CreateDirectory(Root);
        var ownsTemporary = false;
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
            {
                ownsTemporary = true;
                var buffer = new byte[65536];
                long nextCheck = 0;
                while (true)
                {
                    var read = await input.ReadAsync(buffer, cancellationToken);
                    if (read == 0) break;
                    if (output.Position >= nextCheck)
                    {
                        var drive = new DriveInfo(Path.GetPathRoot(Root)!);
                        if (drive.AvailableFreeSpace < 256L * 1024 * 1024) throw new ServiceFault(507, "코드 저장 공간이 부족합니다.");
                        nextCheck = output.Position + 8 * 1024 * 1024;
                    }
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
                await output.FlushAsync(cancellationToken);
                output.Flush(true);
            }
            var source = await DescribePath(key, temporary, cancellationToken);
            if (expected is not null) VerifySnapshot(source, expected);
            if (authorizeReplacement is not null && !await authorizeReplacement()) throw SnapshotMismatch();
            File.Move(temporary, path, overwrite: authorizeReplacement is not null);
            return source;
        }
        finally { if (ownsTemporary) File.Delete(temporary); }
    }
    // File handle is the read lease. Old immutable versions are retained until offline reconciliation.
    public FileStream Open(Guid key, string language = "javascript") => new(ResolvePath(key, language), FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
    public Task<SourceReference> Describe(Guid key, string language = "javascript") =>
        DescribePath(key, ResolvePath(key, language));

    private static async Task<SourceReference> DescribePath(Guid key, string path, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return new SourceReference { SourceKey = key, ByteLength = stream.Length, Sha256 = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant() };
    }

    private static bool SnapshotMatches(SourceReference snapshot, SourceReference expected) =>
        snapshot.ByteLength == expected.ByteLength && string.Equals(snapshot.Sha256, expected.Sha256, StringComparison.OrdinalIgnoreCase);

    private static SourceReference VerifySnapshot(SourceReference snapshot, SourceReference expected) =>
        SnapshotMatches(snapshot, expected) ? snapshot : throw SnapshotMismatch();

    private static ServiceFault SnapshotMismatch() =>
        new(503, "경기 기록용 코드가 실행한 코드와 일치하지 않습니다.", "history_source_mismatch");
    public async Task<SourceReference> Copy(Guid key, ISourceStore destination, string language = "javascript")
    {
        await using var stream = Open(key, language);
        return await destination.Put(stream, language: language);
    }
    public Task Delete(Guid key, string language = "javascript") { File.Delete(PathFor(key, language)); return Task.CompletedTask; }
}
