using System.Text.Json;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Execution.Host.Services;

internal static class GameStorageMaintenance
{
    public static async Task Run(string[] args, StorageSettings settings, IConfiguration configuration)
    {
        if (args.Length != 1) throw new ArgumentException("Use games-status, migrate-games or import-games.");
        switch (args[0])
        {
            case "games-status":
                var status = await GamePostgreSqlMigrations.Status(GameStorage.ConnectionString(configuration));
                Console.WriteLine(JsonSerializer.Serialize(status, Protocol.JsonOptions));
                break;
            case "migrate-games":
                Directory.CreateDirectory(settings.ExecutionRoot);
                using (var lease = new FileStream(Path.Combine(settings.ExecutionRoot, ".writer.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                {
                    var migrated = await GamePostgreSqlMigrations.Apply(GameStorage.ConnectionString(configuration));
                    Console.WriteLine(JsonSerializer.Serialize(migrated, Protocol.JsonOptions));
                }
                break;
            case "import-games":
                await using (var store = GameStorage.Create(configuration, settings))
                {
                    await store.VerifyAsync();
                    var report = await GameJournalImport.Run(settings, store);
                    Console.WriteLine(JsonSerializer.Serialize(report, Protocol.JsonOptions));
                }
                break;
            default: throw new ArgumentException("Unknown game maintenance command.");
        }
    }
}

public sealed class GameStorageReadiness(IGameRecordStore store) : IReadinessProbe
{
    public async Task<IReadOnlyDictionary<string, string>> CheckAsync(CancellationToken cancellationToken)
    {
        string status = "ready";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try { await store.VerifyAsync(deadline.Token); }
        catch (Exception error) when (error is ServiceFault or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        { status = "unavailable"; }
        return new Dictionary<string, string> { ["game-storage"] = status };
    }
}
