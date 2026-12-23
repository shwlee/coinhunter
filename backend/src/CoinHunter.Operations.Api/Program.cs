using CoinHunter.Contracts;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Operations.Api.Services;

var isMaintenance = args.FirstOrDefault() == "maintenance";
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = isMaintenance ? [] : args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false).AddEnvironmentVariables();
if (!isMaintenance && args.Length > 0) builder.Configuration.AddCommandLine(args);
if (builder.Environment.IsDevelopment())
{
    var backendRoot = new StorageSettings(builder.Configuration).BackendRoot;
    var local = new ConfigurationBuilder()
        .AddJsonFile(Path.Combine(backendRoot, "appsettings.dev.json"), optional: true, reloadOnChange: false)
        .Build();
    if (local.GetConnectionString("Operations") is { } connectionString && !string.IsNullOrWhiteSpace(connectionString))
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Operations"] = connectionString });
    builder.Configuration.AddEnvironmentVariables();
    if (!isMaintenance && args.Length > 0) builder.Configuration.AddCommandLine(args);
}
var storage = new StorageSettings(builder.Configuration);
if (isMaintenance)
{
    try { await Maintenance.Run(args.Skip(1).ToArray(), storage, builder.Configuration); }
    catch (Exception error) when (error is ServiceFault or IOException or InvalidDataException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
    {
        Console.Error.WriteLine(error is ServiceFault ? error.Message : "Maintenance failed. Verify arguments, storage/export integrity, and stop Operations first.");
        Environment.ExitCode = 1;
    }
    return;
}
var settings = BackendSettings.Read(builder.Configuration, builder.Environment, Protocol.OperationsService);
builder.AddBackendFoundation(settings);
builder.Services.AddSingleton(storage);
builder.Services.AddSingleton<GameContent>();
builder.Services.AddSingleton<AlgorithmLanguages>();
builder.Services.AddSingleton<IAccountStore>(services => OperationsStorage.Create(services.GetRequiredService<IConfiguration>(), storage));
builder.Services.AddSingleton<ISourceStore>(services => OperationsStorage.Sources(services.GetRequiredService<IConfiguration>(), storage));
builder.Services.AddSingleton<IMapStore>(services => OperationsStorage.Maps(storage,
    services.GetRequiredService<GameContent>(), services.GetRequiredService<IAccountStore>()));
builder.Services.AddSingleton<AccountService>();
builder.Services.AddSingleton<SessionService>();
builder.Services.AddSingleton<IGoogleIdentityVerifier, GoogleIdentityVerifier>();
builder.Services.AddSingleton<GoogleAuthentication>();
builder.Services.AddSingleton<RequestInput>();
builder.Services.AddSingleton<StreamAdmission>();
builder.Services.AddSingleton<ExecutionClient>();
builder.Services.AddSingleton<ITournamentStore>(services => OperationsStorage.Tournaments(storage, services.GetRequiredService<IAccountStore>(),
    services.GetRequiredService<ILoggerFactory>().CreateLogger("TournamentStorage")));
builder.Services.AddSingleton<ITournamentExecutionGateway, TournamentExecutionGateway>();
builder.Services.AddSingleton<TournamentCoordinator>();
builder.Services.AddHostedService(services => services.GetRequiredService<TournamentCoordinator>());
builder.Services.AddSingleton<TournamentEventService>();
builder.Services.AddSingleton<TournamentSpectatingService>();
builder.Services.AddSingleton<AlgorithmValidationService>();
builder.Services.AddHostedService(services => services.GetRequiredService<AlgorithmValidationService>());
builder.Services.AddSingleton<MatchService>();
builder.Services.AddHostedService(services => services.GetRequiredService<MatchService>());
builder.Services.AddHttpClient("execution", client => client.Timeout = TimeSpan.FromSeconds(40)).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, MaxConnectionsPerServer = 32 });
builder.Services.AddHttpClient("execution-candidate-validation",client=>client.Timeout=TimeSpan.FromSeconds(120)).ConfigurePrimaryHttpMessageHandler(()=>new SocketsHttpHandler{AllowAutoRedirect=false,UseCookies=false,UseProxy=false,MaxConnectionsPerServer=2});
// Idle SSE subscribers must not occupy the pool used by start/stop/validation requests.
builder.Services.AddHttpClient("execution-updates", client => client.Timeout = TimeSpan.FromSeconds(15)).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, MaxConnectionsPerServer = 32 });
builder.Services.AddHttpClient("execution-spectators", client => client.Timeout = TimeSpan.FromSeconds(15)).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, MaxConnectionsPerServer = 32 });
builder.Services.AddHttpClient("execution-replays", client => client.Timeout = TimeSpan.FromSeconds(40)).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, MaxConnectionsPerServer = 32 });
builder.Services.AddHttpClient("google", client => client.Timeout = TimeSpan.FromSeconds(10)).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddHttpClient<IReadinessProbe, ExecutionDependencyProbe>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(1);
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    UseProxy = false,
    ConnectTimeout = TimeSpan.FromMilliseconds(500),
    MaxConnectionsPerServer = 8,
    PooledConnectionLifetime = TimeSpan.FromMinutes(1)
});
var app = builder.Build();
try
{
    if (app.Services.GetRequiredService<IAccountStore>() is PostgreSqlAccountStore database)
    {
        await database.VerifySchema();
        await OperationsFileMigration.VerifyCutover(storage, database);
        var content = app.Services.GetRequiredService<GameContent>();
        var maps = (PostgreSqlMapStore)app.Services.GetRequiredService<IMapStore>();
        await maps.VerifyFileMapCutover(new FileMapStore(storage, content, database));
    }
}
catch (ServiceFault error)
{
    Console.Error.WriteLine(error.Message);
    await app.DisposeAsync();
    Environment.ExitCode = 1;
    return;
}
_ = app.Services.GetRequiredService<GoogleAuthentication>();
app.UseBackendFoundation(settings);
await app.RunAsync();
