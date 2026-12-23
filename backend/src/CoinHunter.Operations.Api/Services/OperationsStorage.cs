using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Operations.Api.Services;

public static class OperationsStorage
{
    public static bool UsesPostgreSql(IConfiguration configuration) =>
        configuration["Backend:OperationsStore"]?.Trim().ToLowerInvariant() switch
        {
            null or "" or "file" => false,
            "postgresql" => true,
            _ => throw new ServiceFault(500, "Backend:OperationsStore는 file 또는 postgresql이어야 합니다.", "operations_storage_config")
        };

    public static string ConnectionString(IConfiguration configuration) =>
        configuration.GetConnectionString("Operations") is { } connectionString && !string.IsNullOrWhiteSpace(connectionString)
            ? connectionString
            : throw new ServiceFault(503, "ConnectionStrings:Operations에 PostgreSQL 연결 문자열을 설정하세요.", "operations_database_config");

    public static IAccountStore Create(IConfiguration configuration, StorageSettings settings) =>
        UsesPostgreSql(configuration)
            ? new PostgreSqlAccountStore(settings, ConnectionString(configuration))
            : new FileAccountStore(settings);

    public static IMapStore Maps(StorageSettings settings, GameContent content, IAccountStore store) =>
        store is PostgreSqlAccountStore database
            ? new PostgreSqlMapStore(database, content)
            : new FileMapStore(settings, content, store);

    public static FileSourceStore Sources(IConfiguration configuration, StorageSettings settings) =>
        new(Path.Combine(settings.DataRoot, "accounts", UsesPostgreSql(configuration) ? "postgresql-sources" : "sources"),
            preserveLanguageExtension: true);

    public static ITournamentStore Tournaments(StorageSettings settings, IAccountStore store, ILogger? logger = null) =>
        store is PostgreSqlAccountStore database ? new PostgreSqlTournamentStore(database, logger) :
            new FileTournamentStore(Path.Combine(settings.DataRoot, "tournaments"), logger);
}
