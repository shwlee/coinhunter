using CoinHunter.Contracts;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Execution.Host.Services;
using CoinHunter.Infrastructure.Resources;
using CoinHunter.Infrastructure.Execution;

var isMaintenance = args.FirstOrDefault() == "maintenance";
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = isMaintenance ? [] : args,
    ContentRootPath = AppContext.BaseDirectory
});
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: false).AddEnvironmentVariables();
if (!isMaintenance && args.Length > 0) builder.Configuration.AddCommandLine(args);
var storage = new StorageSettings(builder.Configuration);
if (builder.Environment.IsDevelopment())
{
    var local = new ConfigurationBuilder()
        .AddJsonFile(Path.Combine(storage.BackendRoot, "appsettings.dev.json"), optional: true, reloadOnChange: false)
        .Build();
    if (local.GetConnectionString("Games") is { } connectionString && !string.IsNullOrWhiteSpace(connectionString))
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Games"] = connectionString });
    builder.Configuration.AddEnvironmentVariables();
    if (!isMaintenance && args.Length > 0) builder.Configuration.AddCommandLine(args);
}
if (isMaintenance)
{
    try { await GameStorageMaintenance.Run(args.Skip(1).ToArray(), storage, builder.Configuration); }
    catch (Exception error) when (error is ServiceFault or IOException or InvalidDataException or System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
    {
        Console.Error.WriteLine(error is ServiceFault or InvalidDataException ? error.Message : "Game maintenance failed. Check storage integrity and stop Execution.Host before import or migration.");
        Environment.ExitCode = 1;
    }
    return;
}
var settings = BackendSettings.Read(builder.Configuration, builder.Environment, Protocol.ExecutionService);
builder.AddBackendFoundation(settings);
builder.Services.AddSingleton(storage);
builder.Services.AddSingleton<IGameRecordStore>(_ => GameStorage.Create(builder.Configuration, storage));
builder.Services.AddSingleton<GameRecordIngestion>();
builder.Services.AddSingleton<GameReplayReader>();
builder.Services.AddSingleton<GameContent>();
builder.Services.AddSingleton<AlgorithmLanguages>();
builder.Services.AddSingleton<ExecutionResourceSettings>();
builder.Services.AddSingleton<ExecutionResources>();
builder.Services.AddSingleton<CSharpHostManager>();
builder.Services.AddHostedService(services=>services.GetRequiredService<CSharpHostManager>());
builder.Services.AddHostedService(services => services.GetRequiredService<GameRecordIngestion>());
builder.Services.AddSingleton<ExecutionManager>();
builder.Services.AddHostedService(services => services.GetRequiredService<ExecutionManager>());
builder.Services.AddSingleton<CSharpValidationService>();
builder.Services.AddHostedService(services=>services.GetRequiredService<CSharpValidationService>());
builder.Services.AddSingleton<IReadinessProbe, GameStorageReadiness>();
var app = builder.Build();
try { await app.Services.GetRequiredService<IGameRecordStore>().VerifyAsync(); }
catch (ServiceFault error)
{
    Console.Error.WriteLine(error.Message);
    await app.DisposeAsync();
    Environment.ExitCode = 1;
    return;
}
app.UseBackendFoundation(settings);
await app.RunAsync();
