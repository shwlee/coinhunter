using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Infrastructure.Resources;

namespace CoinHunter.Execution.Host.Services;

public sealed record ValidationRequest(Guid RequestId, ExecutionScope Scope, SourceReference Source, string Language = "javascript");

public sealed class ExecutionRecord
{
    public required ExecutionRequest Request { get; init; }
    public required string Fingerprint { get; init; }
    public string State { get; set; } = "accepted";
    public JsonArray? PreparedPlayers { get; set; }
    public JsonObject? Snapshot { get; set; }
    public JsonObject? Result { get; set; }
    public bool Acknowledged { get; set; }
    public Process? Process { get; set; }
    public int? EnginePid { get; set; }
    public IExecutionResourceGroup? ResourceGroup { get; set; }
    internal List<ICSharpGamePlayer> CSharpPlayers { get; } = [];
    internal CSharpResetPolicy? ResetPolicy {get;init;}
    internal bool Candidate { get; init; }
    internal ResourceProfile? Limits { get; init; }
    internal CSharpGcGameLaunch? GcLaunch { get; set; }
    internal IExecutionResourceGroup? EngineResources { get; set; }
    public ResourceObservation? ResourceUsage { get; set; }
    public SemaphoreSlim Input { get; } = new(1);
    public SemaphoreSlim Persistence { get; } = new(1);
    public bool PrivateCleanupPending { get; set; }
    public CancellationTokenSource Preparation { get; } = new();
    public TaskCompletionSource Prepared { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string? StopReason { get; set; }
    public DateTimeOffset CreatedAt { get; } = DateTimeOffset.UtcNow;
    public object Gate { get; } = new();
    private TaskCompletionSource snapshotChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void NotifySnapshotChanged()
    {
        lock (Gate)
        {
            var previous = snapshotChanged;
            snapshotChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            previous.TrySetResult();
        }
    }
    public async Task WaitForSnapshot(int afterSequence, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Bound an idle wait so Operations can recheck session/owner and send heartbeats.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            while (true)
            {
                Task changed;
                lock (Gate)
                {
                    if ((Snapshot?.Int("sequence", -1) ?? -1) > afterSequence || Result is not null || Closed.Task.IsCompleted) return;
                    changed = snapshotChanged.Task;
                }
                // Capture and check under the same gate: an update before this await is not lost.
                await changed.WaitAsync(deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
    }
}

public sealed class ExecutionManager : IHostedService, IDisposable
{
    private readonly StorageSettings settings;
    private readonly GameContent content;
    private readonly ExecutionResources resources;
    private readonly ExecutionResourceSettings resourceSettings;
    private readonly CSharpValidationService? csharp;
    private readonly AlgorithmLanguages languages;
    private readonly GameRecordIngestion? ingestion;
    private readonly ILogger<ExecutionManager>? logger;
    private readonly string? engineVersion;
    public object ResourceStatus
    {
        get
        {
            var status = JsonSerializer.SerializeToNode(resources.Status, Protocol.JsonOptions)!.AsObject();
            status["retainedExecutions"] = records.Count;
            status["activeExecutions"] = records.Values.Count(record => !record.Closed.Task.IsCompleted);
            return status;
        }
    }
    private readonly ConcurrentDictionary<Guid, ExecutionRecord> records = new();
    // Keep only the compact request identity of locally archived executions.
    private readonly ConcurrentDictionary<Guid, Guid> requestIds = new();
    private readonly SemaphoreSlim admission = new(1);
    // An official request refreshes its admission lease on every capacity retry.
    // Expiry releases the priority gate if Operations stops sending requests.
    private readonly Dictionary<Guid, DateTimeOffset> waitingOfficialAdmissions = [];
    private readonly SemaphoreSlim validations = new(2);
    private readonly ConcurrentDictionary<string, byte> validating = new();
    private readonly FileStream lease;
    private volatile bool stopping;
    private readonly ConcurrentDictionary<Guid, byte> privateCleanup = new();
    private readonly ConcurrentDictionary<Guid, byte> pendingPersistence = new();
    private readonly ConcurrentDictionary<Guid, byte> quarantined = new();
    private readonly CancellationTokenSource maintenanceStop = new();
    private Task maintenance = Task.CompletedTask;
    public ExecutionManager(StorageSettings settings, GameContent content, ExecutionResources resources, ExecutionResourceSettings resourceSettings, CSharpValidationService? csharp = null, IConfiguration? configuration = null, GameRecordIngestion? ingestion = null, ILogger<ExecutionManager>? logger = null)
    {
        this.settings = settings; this.content = content;
        this.resources = resources; this.resourceSettings = resourceSettings;
        this.csharp = csharp;
        this.ingestion = ingestion;
        this.logger = logger;
        engineVersion = configuration?["Backend:EngineVersion"];
        languages = new AlgorithmLanguages(configuration ?? new ConfigurationBuilder().Build());
        Directory.CreateDirectory(settings.ExecutionRoot);
        lease = new FileStream(Path.Combine(settings.ExecutionRoot, ".writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    private string DirectoryFor(Guid id) => Path.Combine(settings.ExecutionRoot, "games", id.ToString());
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Startup/readiness fails closed if this OS cannot apply and verify its limits.
        resources.RecoverAbandonedGroups();
        using (resources.Reserve(resourceSettings.Validation)) { }
        maintenance = Task.Run(() => RetryPrivateCleanup(maintenanceStop.Token));
        var games = Path.Combine(settings.ExecutionRoot, "games"); if (!Directory.Exists(games)) return;
        foreach (var directory in Directory.EnumerateDirectories(games))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Guid.TryParse(Path.GetFileName(directory), out var id)) continue;
            var path = Path.Combine(directory, "request.json");
            try
            {
                if (!File.Exists(path))
                    throw new InvalidDataException("Missing execution request.");
                var request = JsonSerializer.Deserialize<ExecutionRequest>(await File.ReadAllTextAsync(path, cancellationToken), Protocol.JsonOptions)
                    ?? throw new InvalidDataException("Invalid execution request.");
                if (request.MatchId != id) throw new InvalidDataException("Execution request directory mismatch.");
                ContractValidation.Execution(request, allowCSharpCandidate: true);
                await RecoverRecord(request, directory, File.GetCreationTimeUtc(path), cancellationToken);
            }
            catch (Exception error) when (RecoveryError(error))
            {
                quarantined[id] = 0;
                logger?.LogError("Game {Id} recovery quarantined ({ErrorType}).", id, error.GetType().Name);
                if (ingestion is not null)
                    await ingestion.Quarantine(id, "request-recovery-failed", error.GetType().Name);
            }
        }
    }
    private static bool RecoveryError(Exception error) => error is IOException or UnauthorizedAccessException or JsonException
        or InvalidDataException or InvalidOperationException or ArgumentException or FormatException or OverflowException;

    private async Task<JsonObject> ReadRecoveryDocument(string path, Guid id)
    {
        try { return await AtomicFile.Read(path, new JsonObject()); }
        catch (Exception error) when (RecoveryError(error))
        {
            logger?.LogWarning("Game {Id} public recovery document unavailable ({ErrorType}).", id, error.GetType().Name);
            return new();
        }
    }

    private async Task<JournalRecovery.Recovery> RecoverPublicJournal(Guid id)
    {
        try { return await JournalRecovery.Scan(settings.ExecutionRoot, id); }
        catch (Exception error) when (RecoveryError(error))
        {
            logger?.LogWarning("Game {Id} public journal recovery failed ({ErrorType}).", id, error.GetType().Name);
            return new(new JsonObject { ["status"] = "failed", ["key"] = id.ToString(), ["durableThroughSeq"] = 0 }, null);
        }
    }

    private async Task RecoverRecord(ExecutionRequest request, string directory, DateTimeOffset createdAt, CancellationToken token)
    {
        RememberRequest(request);
        var state = await ReadRecoveryDocument(Path.Combine(directory, "status.json"), request.MatchId);
        var record = new ExecutionRecord { Request = request, Fingerprint = Fingerprint(request), State = state.Text("state", "failed"),
            Snapshot = state["snapshot"] as JsonObject, Result = state["result"] as JsonObject, Acknowledged = state.Bool("acknowledged") };
        if (record.Result is not null && !ValidResult(record.Result, request)) { record.Result = null; record.Acknowledged = false; }
        var publicRecording = record.Result?["recording"] as JsonObject;
        bool needsResult = record.Result is null || IsRecoveryFailure(record.Result);
        if (needsResult)
        {
            var receipt = await ReadRecoveryDocument(Path.Combine(settings.ExecutionRoot, "journals", request.MatchId + ".result.json"), request.MatchId);
            if (receipt.Int("contractVersion") == 1 && receipt.Text("matchId") == request.MatchId.ToString() &&
                receipt["payload"] is JsonObject result && ValidResult(result, request))
                SetRecoveredResult(record, result.CloneObject());
        }
        JournalRecovery.Recovery? recovery = null;
        if (record.Result?["recording"]?.Text("status") != "complete" || needsResult ||
            !File.Exists(Path.Combine(settings.ExecutionRoot, "journals", request.MatchId + ".jsonl")))
        {
            recovery = await RecoverPublicJournal(request.MatchId);
            if (record.Result is not null)
            {
                if (record.Result["recording"]?["receiptStatus"] is { } receiptStatus)
                    recovery.Recording["receiptStatus"] = receiptStatus.DeepClone();
                record.Result["recording"] = recovery.Recording.DeepClone();
            }
            publicRecording = recovery.Recording;
        }
        if (record.Result is null || IsRecoveryFailure(record.Result))
        {
            if (!await TryRecoverPrivate(record, publicRecording ?? MissingRecording(request.MatchId), token) &&
                (recovery is null || !RecoverFinished(record, recovery)))
            {
                record.State = "failed";
                record.Result ??= Failure(record, "execution-host-restarted", publicRecording ?? MissingRecording(request.MatchId));
            }
        }
        if (record.State is not ("closed" or "failed")) record.State = record.Result!.Text("outcome") == "failed" ? "failed" : "closed";
        records[request.MatchId] = record;
        if (File.Exists(Path.Combine(directory, GameRecordIngestion.Marker)))
            ingestion?.Track(request, createdAt, record.Result!);
        record.Closed.TrySetResult();
        TryPrivateCleanup(record);
        if (JsonNode.DeepEquals(state, View(record, finalizedOnly:false)) || await PersistTerminal(record))
            ReleaseCompletedRecord(record);
    }

    private void RememberRequest(ExecutionRequest request)
    {
        if (requestIds.GetOrAdd(request.RequestId, request.MatchId) != request.MatchId)
            throw new InvalidDataException("Execution request identity conflict.");
    }

    private async Task CheckRequestIdentity(ExecutionRequest request, CancellationToken token, bool fencing = false)
    {
        var existing = requestIds.TryGetValue(request.RequestId, out var id) ? id :
            ingestion is null ? (Guid?)null : await ingestion.FindExecutionByRequest(request.RequestId, token);
        if (existing.HasValue && existing.Value != request.MatchId)
            throw new ServiceFault(409, "실행 요청 ID가 이미 사용되었습니다.");
        if (existing.HasValue && !fencing)
            throw new ServiceFault(503, "기존 경기 기록 복구 확인이 필요합니다.", Protocol.ExecutionRecoveryQuarantinedCode);
    }

    private void ReleaseCompletedRecord(ExecutionRecord record)
    {
        var id = record.Request.MatchId;
        if (record.Closed.Task.IsCompletedSuccessfully && !record.PrivateCleanupPending &&
            !pendingPersistence.ContainsKey(id) && record.Result is not null && record.State is "closed" or "failed" &&
            records.TryRemove(new KeyValuePair<Guid, ExecutionRecord>(id, record)))
            record.Process?.Dispose();
    }

    private static ExecutionRecord ArchivedRecord(ExecutionRequest request, JsonObject status, JsonObject result)
    {
        var record = new ExecutionRecord
        {
            Request = request, Fingerprint = Fingerprint(request), Result = result,
            State = status.Text("state") is "closed" or "failed" ? status.Text("state") :
                result.Text("outcome") == "failed" ? "failed" : "closed",
            Snapshot = status["snapshot"] as JsonObject ?? result["snapshot"] as JsonObject,
            Acknowledged = status.Bool("acknowledged"),
            EnginePid = status["enginePid"]?.GetValue<int>(),
            ResourceUsage = status["resourceUsage"]?.Deserialize<ResourceObservation>(Protocol.JsonOptions)
        };
        record.Prepared.TrySetResult();
        record.Closed.TrySetResult();
        return record;
    }

    private async Task<ExecutionRecord?> FindRecord(Guid id, CancellationToken token, ExecutionRequest? fenceRequest = null)
    {
        if (records.TryGetValue(id, out var active)) return active;
        if (quarantined.ContainsKey(id))
            throw new ServiceFault(503, "경기 기록 복구 확인이 필요합니다.", Protocol.ExecutionRecoveryQuarantinedCode);
        var directory = DirectoryFor(id);
        var path = Path.Combine(directory, "request.json");
        if (File.Exists(path))
        {
            try
            {
                var request = JsonSerializer.Deserialize<ExecutionRequest>(await File.ReadAllTextAsync(path, token), Protocol.JsonOptions)
                    ?? throw new InvalidDataException("Missing execution identity.");
                if (request.MatchId != id) throw new InvalidDataException("Execution identity mismatch.");
                var status = await AtomicFile.Read(Path.Combine(directory, "status.json"), new JsonObject());
                if (status.Bool("resultFinalized") && status["result"] is JsonObject result && ValidResult(result, request))
                    return ArchivedRecord(request, status, result);
                // Admission can publish the request file before the live record.
                if (records.TryGetValue(id, out active)) return active;
                throw new ServiceFault(503, "경기 기록 복구 확인이 필요합니다.", Protocol.ExecutionRecoveryQuarantinedCode);
            }
            catch (Exception error) when (RecoveryError(error))
            {
                throw new ServiceFault(503, "경기 기록 복구 확인이 필요합니다.", Protocol.ExecutionRecoveryQuarantinedCode);
            }
        }
        // Archived request directories are optional once the game DB contains
        // the durable terminal identity. Never re-admit that execution ID.
        if (ingestion is not null && await ingestion.FindGame(id, token) is { } stored)
        {
            var request = stored.Registration.Request;
            if (stored.Result is null)
            {
                if (fenceRequest is not null && Fingerprint(request) == Fingerprint(fenceRequest)) return null;
                throw new ServiceFault(503, "게임 DB의 기존 실행 종료를 확인해야 합니다.", Protocol.ExecutionRecoveryQuarantinedCode);
            }
            var final = stored.Result.Result with { ResultVersion = 1 };
            if (request.Options.Mode == "public-duel")
                final = final with { OfficialTiming = final.OfficialTiming?.Where(t => t.PlayerId != 1).ToArray() };
            ContractValidation.FinalResult(final, request);
            return ArchivedRecord(request, new JsonObject(), JsonSerializer.SerializeToNode(final, Protocol.JsonOptions)!.AsObject());
        }
        return null;
    }

    private static JsonObject MissingRecording(Guid id) => new() { ["status"] = "failed", ["key"] = id.ToString(), ["durableThroughSeq"] = 0 };
    private static bool IsRecoveryFailure(JsonObject result) =>
        result.Text("outcome") == "failed" && result.Text("reason") is "execution-host-restarted" or "runtime-failure" or "recording-recovery-failed";
    private static void SetRecoveredResult(ExecutionRecord record, JsonObject result)
    {
        record.Result = result;
        record.Snapshot = result["snapshot"]?.CloneObject();
        record.State = "closed";
        record.Acknowledged = false;
    }

    private async Task<bool> TryRecoverPrivate(ExecutionRecord record, JsonObject publicRecording, CancellationToken token = default)
    {
        // The private receipt is created before the public receipt. It contains
        // the authoritative score even when the public projection was lost.
        try
        {
            var receipt = await PrivateGameReceipt.Read(settings.ExecutionRoot, record.Request, token);
            var privateResult = receipt?.Result;
            if (privateResult is null)
            {
                var recovery = await JournalRecovery.Scan(settings.ExecutionRoot, record.Request.MatchId, GameRecordIngestion.JournalDirectory);
                privateResult = PrivateGameReceipt.RecoverScore(record.Request, recovery);
                if (privateResult is null) return false;
            }
            var recording = publicRecording.Deserialize<RecordingReference>(Protocol.JsonOptions) ?? new() { Status = "failed" };
            var result = privateResult with
            {
                Recording = recording with { ReceiptStatus = receipt is null ? "private-score-recovered" : "private-recovered" },
                OfficialTiming = privateResult.OfficialTiming?.Where(t => record.Request.Options.Mode != "public-duel" || t.PlayerId != 1).ToArray()
            };
            var payload = JsonSerializer.SerializeToNode(result, Protocol.JsonOptions)!.AsObject();
            if (record.Request.Options.Mode == "public-duel" && payload["snapshot"]?["logs"] is JsonArray logs)
                for (int i = logs.Count - 1; i >= 0; i--)
                    if (logs[i].Int("player", -1) == 1) logs.RemoveAt(i);
            if (!ValidResult(payload, record.Request)) return false;
            SetRecoveredResult(record, payload);
            return true;
        }
        catch (Exception error) when (RecoveryError(error))
        {
            logger?.LogWarning("Game {Id} private receipt recovery failed ({ErrorType}).", record.Request.MatchId, error.GetType().Name);
            return false;
        }
    }
    private static string Fingerprint(ExecutionRequest request) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, Protocol.JsonOptions)));
    private bool HasWaitingOfficialAdmission()
    {
        foreach (var expired in waitingOfficialAdmissions.Where(pair => pair.Value <= DateTimeOffset.UtcNow).Select(pair => pair.Key).ToArray())
            waitingOfficialAdmissions.Remove(expired);
        return waitingOfficialAdmissions.Count > 0;
    }
    public async Task<ExecutionRecord> Accept(ExecutionRequest request, CancellationToken cancellationToken, bool candidate = false)
    {
        await admission.WaitAsync(cancellationToken);
        ExecutionRecord record;
        bool official = request.Tournament?.Purpose == "official";
        try
        {
            if (quarantined.ContainsKey(request.MatchId))
                throw new ServiceFault(409, "복구 확인이 필요한 경기 ID입니다.");
            // Exact retries and terminal cancellation fences are lookups, even after
            // language disablement. Never start another process for an existing ID.
            if (await FindRecord(request.MatchId, cancellationToken) is { } found)
            {
                if (found.Fingerprint != Fingerprint(request)) throw new ServiceFault(409, "경기 ID와 요청 내용이 충돌합니다.");
                waitingOfficialAdmissions.Remove(request.MatchId);
                return found;
            }
            if (stopping) throw new ServiceFault(503, "실행 서비스 종료 중입니다.");
            bool beta = !candidate && request.Participants?.Any(p => p?.Language == "csharp") == true;
            ContractValidation.Execution(request, candidate || beta);
            // Built-in JS dummies remain engine fixtures even when user JS support is disabled.
            if (!candidate)
                foreach (var player in request.Tournament is not null
                    ? request.Participants!.Where(p => p.Tournament!.SubmissionId.HasValue)
                    : request.Participants!.Take(request.Options.Mode == "practice" ? 1 : 2))
                    if (player.Language == "javascript")
                    {
                        if (request.Tournament is not null && !languages.JavaScriptEnabled)
                            throw new ServiceFault(409, "JavaScript 지원이 서버 설정에서 비활성화되었습니다.");
                        languages.Require(player.Language, request.Scope.Kind == "user");
                    }
            if (candidate && (csharp?.GameCandidateEnabled != true || !request.Participants!.Any(p => p.Language == "csharp"))) throw new ServiceFault(503, "C# 게임 후보 실행은 비활성입니다.");
            if (beta && (csharp?.PublicBetaEnabled != true || request.Scope.Kind != "user"))
                throw new ServiceFault(request.Tournament is null ? 503 : 409, "C# 베타 지원이 활성화되지 않았습니다.");
            if (beta && request.Tournament is null && request.Participants!.Count(p => p.Language == "csharp") > 2)
                throw new ServiceFault(400, "C# 베타는 일반 게임당 최대 두 실행기를 지원합니다.");
            var resetPolicy = beta ? csharp?.PublicResetPolicy : candidate ? csharp?.ResetPolicy : null;
            if (request.Tournament is not null && resetPolicy is not null)
                resetPolicy = resetPolicy with { Game = resourceSettings.TournamentGame };
            CSharpResetPolicy? reset;
            try { reset = resetPolicy?.ForGame(request.Participants!.Count(p => p.Language == "csharp"), request.Participants!.Count(p => p.Language == "javascript")); }
            catch (ServiceFault fault) when (request.Tournament is not null && fault.Status == 429)
            { throw new ServiceFault(409, fault.Message); }
            var limits = reset?.Game ?? (request.Tournament is not null ? resourceSettings.TournamentGame : beta ? resourceSettings.CSharpBetaGame : resourceSettings.Game);
            if (request.Tournament is not null && (limits.MemoryBytes > resourceSettings.TotalMemoryBytes || limits.ProcessCount > resourceSettings.TotalProcesses))
                throw new ServiceFault(409, "대회 경기의 자원 설정이 서버 전체 실행 한도를 초과합니다.");
            candidate |= beta;
            var map = JsonSerializer.SerializeToNode(request.Map, Protocol.JsonOptions)!.AsObject(); map["schemaVersion"] = 1; map["name"] = "Execution snapshot"; map["description"] = "";
            MapRules.Validate(map, content, true);
            await CheckRequestIdentity(request, cancellationToken);
            if (HasWaitingOfficialAdmission() && !official)
                throw new ServiceFault(429, "공식 대회 경기가 실행 자원을 기다리고 있습니다.");
            if (official)
            {
                // Keep running ordinary games and other official games intact.
                // Administrator trials yield their reservations when necessary.
                foreach (var trial in records.Values.Where(r => r.Request.Tournament?.Purpose == "test" && !r.Closed.Task.IsCompleted)
                    .OrderBy(r => r.CreatedAt))
                {
                    if (resources.CanReserve(limits) && records.Values.Count(r => !r.Closed.Task.IsCompleted) < Protocol.MaxConcurrentGames)
                        break;
                    try { await Stop(trial, "tournament-priority"); }
                    catch (TimeoutException)
                    {
                        logger?.LogWarning("Tournament trial {Id} cleanup is still pending.", trial.Request.MatchId);
                        throw new ServiceFault(429, "시험 경기의 실행 자원 정리를 기다리고 있습니다.");
                    }
                }
            }
            if (records.Values.Count(value => !value.Closed.Task.IsCompleted) >= Protocol.MaxConcurrentGames) throw new ServiceFault(429, "동시 경기 한도에 도달했습니다.");
            record = new ExecutionRecord { Request = request, Fingerprint = Fingerprint(request), Candidate = candidate, Limits = limits,ResetPolicy=reset };
            if (candidate && request.Tournament is null) record.Preparation.CancelAfter(TimeSpan.FromSeconds(120));
            record.ResourceGroup = resources.Reserve(limits);
            try
            {
                if(candidate&&reset is null)record.GcLaunch=csharp!.PlanGcGame(request,record.ResourceGroup,limits);
                var directory = DirectoryFor(request.MatchId); Directory.CreateDirectory(directory);
                if (ingestion is not null)
                    await AtomicFile.Json(Path.Combine(directory, GameRecordIngestion.Marker), new JsonObject { ["version"] = 1 });
                await AtomicFile.Json(Path.Combine(directory, "request.json"), JsonSerializer.SerializeToNode(request, Protocol.JsonOptions)!);
            }
            catch { record.Preparation.Dispose(); record.ResourceGroup.Dispose(); throw; }
            records[request.MatchId] = record;
            RememberRequest(request);
            waitingOfficialAdmissions.Remove(request.MatchId);
            ingestion?.Track(request, record.CreatedAt);
        }
        // Only failures before registration carry the definitive rejection code.
        // Preparation/start failures and lost replies remain potentially accepted.
        catch (ServiceFault fault)
        {
            if (official && fault.Status == 429) waitingOfficialAdmissions[request.MatchId] = DateTimeOffset.UtcNow.AddSeconds(30);
            else if (official) waitingOfficialAdmissions.Remove(request.MatchId);
            throw new ServiceFault(fault.Status, fault.Message, Protocol.AdmissionRejectedCode);
        }
        catch (InvalidDataException fault)
        {
            if (official) waitingOfficialAdmissions.Remove(request.MatchId);
            throw new ServiceFault(400, fault.Message, Protocol.AdmissionRejectedCode);
        }
        finally { admission.Release(); }
        _ = Run(record);
        // Tournament admission is durable at this point. The coordinator polls
        // readiness independently; loss of an HTTP reply cannot cancel loading.
        if (request.Tournament is not null) return record;
        try { await record.Prepared.Task.WaitAsync(TimeSpan.FromSeconds(candidate ? 120 : 20), cancellationToken); }
        catch { await Stop(record, "prepare-failed"); throw new ServiceFault(400, "알고리즘을 준비하지 못했습니다. 코드 검사를 실행하세요."); }
        return record;
    }
    private async Task CopySource(SourceReference source, string directory, CancellationToken token)
    {
        var exchange = new FileSourceStore(settings.ExchangeRoot);
        var actual = await exchange.Describe(source.SourceKey);
        if (actual.Sha256 != source.Sha256 || actual.ByteLength != source.ByteLength) throw new InvalidDataException("Source integrity failure.");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, source.SourceKey + ".js");
        if (File.Exists(path)) return;
        await using var input = exchange.Open(source.SourceKey);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        await input.CopyToAsync(output, token); await output.FlushAsync(token); output.Flush(true);
    }
    private ProcessStartInfo StartInfo(string entry, string sourceDirectory)
    {
        var info = new ProcessStartInfo(settings.NodeExecutable) { WorkingDirectory = settings.BackendRoot, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add(Path.Combine(settings.BackendRoot, "node/src/execution", entry));
        // Algorithms must never inherit OAuth/internal keys from their parent host.
        var allowed = new HashSet<string>(["PATH", "PATHEXT", "SYSTEMROOT", "WINDIR", "TEMP", "TMP", "COMSPEC"], StringComparer.OrdinalIgnoreCase);
        foreach (var key in info.Environment.Keys.ToArray()) if (!allowed.Contains(key)) info.Environment.Remove(key);
        info.Environment["COINHUNTER_ENGINE_SOURCES"] = sourceDirectory;
        return info;
    }
    private async Task Run(ExecutionRecord record)
    {
        var directory = DirectoryFor(record.Request.MatchId);
        Process? process = null;
        bool receivedFinalResult = false;
        try
        {
            var sourceDirectory = Path.Combine(directory, "sources");
            foreach (var participant in record.Request.Participants) await CopySource(participant.Source, sourceDirectory, record.Preparation.Token);
            if (record.Candidate)
            {
                record.EngineResources=record.ResetPolicy is { } resetting?record.ResourceGroup!.CreateChild(resetting.Engine):record.GcLaunch?.Admission.CreateEngineScope();
                int gcIndex=0;
                foreach (var player in record.Request.Participants.Where(p => p.Language == "csharp"))
                    record.CSharpPlayers.Add(await csharp!.PreparePlayer(record.Request, player, Path.Combine(sourceDirectory, player.Source.SourceKey + ".js"), record.ResourceGroup!, record.Limits ?? resourceSettings.Game, record.Preparation.Token,record.GcLaunch,gcIndex++,record.ResetPolicy));
                await AtomicFile.Json(Path.Combine(directory, "csharp-runners.private.json"), new JsonObject { ["gameId"] = record.Request.MatchId.ToString(), ["players"] = new JsonArray(record.CSharpPlayers.Select(p => (JsonNode)p.Descriptor.DeepClone()).ToArray()) });
            }
            record.Preparation.Token.ThrowIfCancellationRequested();
            var info = StartInfo("engine-host.js", sourceDirectory); info.Environment["COINHUNTER_ENGINE_LOGS"] = Path.Combine(settings.ExecutionRoot, "journals");
            if (ingestion is not null)
                info.Environment["COINHUNTER_ENGINE_PRIVATE_LOGS"] = Path.Combine(settings.ExecutionRoot, GameRecordIngestion.JournalDirectory);
            if (!string.IsNullOrWhiteSpace(engineVersion)) info.Environment["COINHUNTER_ENGINE_VERSION"] = engineVersion;
            if (record.Candidate) info.Environment["COINHUNTER_CSHARP_CANDIDATE_SNAPSHOT"] = Path.Combine(directory, "csharp-runners.private.json");
            process = new Process { StartInfo = info }; record.Process = process;
            if (!process.Start()) throw new IOException("Engine start failed.");
            (record.EngineResources??record.ResourceGroup!).Assign(process); // Before initialize can load user code or spawn players.
            record.EnginePid = process.Id;
            _ = DiscardDiagnostics(process.StandardError);
            await Send(record, "initialize", JsonSerializer.SerializeToElement(record.Request, Protocol.JsonOptions));
            using var deadline = new CancellationTokenSource(TimeSpan.FromHours(24));
            while (await EngineFrameCodec.ReadAsync(process.StandardOutput.BaseStream, deadline.Token) is { } message)
            {
                if (message.MatchId != record.Request.MatchId) throw new InvalidDataException("Wrong match envelope.");
                var payload = JsonNode.Parse(message.Payload.GetRawText())!.AsObject();
                lock (record.Gate)
                {
                    switch (message.Type)
                    {
                        case "prepared":
                            record.PreparedPlayers = payload["standings"] as JsonArray;
                            record.State = "prepared";
                            record.Prepared.TrySetResult();
                            _ = ExpirePreparation(record);
                            break;
                        case "snapshot": record.Snapshot = payload; break;
                        case "recording-status":
                            if (payload.Text("stream") != "private" || payload["durableThroughSeq"] is not JsonValue watermark ||
                                !watermark.TryGetValue<long>(out var sequence) || sequence is < 1 or > OfficialCallTiming.MaxSafeInteger)
                                throw new InvalidDataException("Invalid recording watermark.");
                            ingestion?.Durable(record.Request.MatchId, sequence);
                            break;
                        case "closed":
                            var result = payload.Deserialize<FinalExecutionResult>(Protocol.JsonOptions)!;
                            ContractValidation.FinalResult(result, record.Request);
                            record.Snapshot = payload["snapshot"]?.CloneObject() ?? record.Snapshot; record.Result = payload; record.State = "closed";
                            receivedFinalResult = true; break;
                        case "failed": record.State = "failed"; record.StopReason = "runtime-failure"; throw new IOException("Engine reported failure.");
                        case "ack": break;
                        default: throw new InvalidDataException("Unexpected engine reply.");
                    }
                }
                record.NotifySnapshotChanged();
                if (message.Type == "closed") break;
            }
            if (record.Result is null) throw new IOException("Engine disconnected.");
        }
        catch
        {
            lock (record.Gate)
            {
                record.State = "failed";
                record.Result ??= Failure(record, record.StopReason ?? "runtime-failure", new JsonObject { ["status"] = "partial", ["key"] = record.Request.MatchId.ToString(), ["durableThroughSeq"] = 0 });
            }
            record.NotifySnapshotChanged();
        }
        finally
        {
            if (process is not null)
            {
                try { process.StandardInput.Close(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
                // Group disposal below is the authoritative descendant cleanup. A failed
                // root kill/wait must not bypass it or wait forever before reaching it.
                catch { try { process.Kill(true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); } catch { } }
            }
            record.Prepared.TrySetException(new IOException("Engine preparation failed."));
            if (record.Request.Tournament is not null) _ = record.Prepared.Task.Exception;
            var resourcesReleased = false;
            try
            {
                try
                {
                    // Telemetry failure must never skip actual descendant termination.
                    try { record.ResourceUsage = record.ResourceGroup?.Observe(); }
                    catch { record.ResourceUsage = null; }
                    if (record.ResourceUsage?.OomKills > 0)
                        record.Result = Failure(record, "resource-memory-limit", new JsonObject { ["status"] = "partial", ["key"] = record.Request.MatchId.ToString(), ["durableThroughSeq"] = 0 });
                    Exception? cleanupFailure = null;
                    // Manager-owned children share this game's OS scope. Drain
                    // their sessions/leases before releasing the parent budget.
                    try { await Task.WhenAll(record.CSharpPlayers.Select(player => player.Close())); } catch (Exception error) { cleanupFailure ??= error; }
                    try { record.EngineResources?.Dispose(); } catch (Exception error) { cleanupFailure ??= error; }
                    try { record.ResourceGroup?.Dispose(); } catch (Exception error) { cleanupFailure ??= error; }
                    if (cleanupFailure is not null) throw new IOException("Game resource cleanup unconfirmed.", cleanupFailure);
                    resourcesReleased = true;
                }
                catch
                {
                    record.State = "cleanup-unconfirmed";
                    record.Result = Failure(record, "resource-cleanup-unconfirmed", new JsonObject { ["status"] = "partial", ["key"] = record.Request.MatchId.ToString(), ["durableThroughSeq"] = 0 });
                }
                if (resourcesReleased) { record.CSharpPlayers.Clear(); TryPrivateCleanup(record); }
                if (record.Result?["recording"]?.Text("status") != "complete")
                {
                    var recovery = resourcesReleased ? await RecoverPublicJournal(record.Request.MatchId) :
                        new JournalRecovery.Recovery(MissingRecording(record.Request.MatchId), null);
                    if (receivedFinalResult || !resourcesReleased || record.ResourceUsage?.OomKills > 0 ||
                        !await TryRecoverPrivate(record, recovery.Recording) && !RecoverFinished(record, recovery))
                        record.Result!["recording"] = recovery.Recording;
                }
                if (resourcesReleased && record.Result is { } result) ingestion?.Terminal(record.Request.MatchId, result);
                await PersistTerminal(record);
            }
            finally
            {
                if (resourcesReleased)
                {
                    record.Closed.TrySetResult();
                    // Persist the terminal cleanup confirmation before eviction.
                    if (await PersistTerminal(record)) ReleaseCompletedRecord(record);
                }
                record.NotifySnapshotChanged();
            }
        }
    }
    private static async Task DiscardDiagnostics(StreamReader reader) { var buffer = new char[4096]; while (await reader.ReadAsync(buffer) != 0) { } }
    private static bool ValidResult(JsonObject payload, ExecutionRequest request)
    {
        try
        {
            var result = payload.Deserialize<FinalExecutionResult>(Protocol.JsonOptions);
            if (result is null) return false;
            ContractValidation.FinalResult(result, request);
            return true;
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or InvalidOperationException)
        {
            return false;
        }
    }

    // A terminal score event precedes runner cleanup. If cleanup is confirmed
    // but the engine was killed before the final receipt, keep the durable
    // score and the timing observations available at that exact boundary.
    internal static bool RecoverFinished(ExecutionRecord record, JournalRecovery.Recovery recovery)
    {
        if (recovery.Finished is not { } finish || finish["game"] is not JsonObject game ||
            game["status"] is not JsonValue status || !status.TryGetValue<string>(out var state) || state != "finished" ||
            game["reason"] is not JsonValue reason || !reason.TryGetValue<string>(out var endReason) || endReason != "coins-collected" ||
            game["players"] is not JsonArray players) return false;
        var scores = new JsonArray();
        foreach (var player in players)
        {
            if (player is not JsonObject row || row["id"] is not JsonValue id ||
                !id.TryGetValue<int>(out var index) || row["score"] is not JsonValue points ||
                !points.TryGetValue<int>(out var score)) return false;
            scores.Add(new JsonObject { ["playerId"] = index, ["score"] = score });
        }
        var snapshot = new JsonObject
        {
            ["sequence"] = (record.Snapshot?.Int("sequence") ?? 0) + 1,
            ["game"] = game.DeepClone(),
            ["logs"] = record.Snapshot?["logs"]?.DeepClone() ?? new JsonArray()
        };
        var recording = recovery.Recording.CloneObject();
        recording["receiptStatus"] = "recovered-score";
        var payload = new JsonObject
        {
            ["contractVersion"] = 1, ["matchId"] = record.Request.MatchId.ToString(),
            ["resultVersion"] = 1, ["outcome"] = "finished", ["reason"] = "coins-collected",
            ["scores"] = scores, ["snapshot"] = snapshot.DeepClone(), ["recording"] = recording,
            ["officialTiming"] = finish["officialTiming"]?.DeepClone()
        };
        if (!ValidResult(payload, record.Request))
        {
            // Invalid timing cannot override a valid score. The original journal
            // is retained for subsequent official reconciliation.
            payload.Remove("officialTiming");
            if (!ValidResult(payload, record.Request)) return false;
        }
        record.Result = payload;
        record.Snapshot = snapshot;
        record.State = "closed";
        return true;
    }
    private static JsonObject Failure(ExecutionRecord record, string reason, JsonObject recording) => new()
    {
        ["contractVersion"] = 1,
        ["matchId"] = record.Request.MatchId.ToString(),
        ["resultVersion"] = 1,
        ["outcome"] = "failed",
        ["reason"] = reason,
        ["scores"] = new JsonArray(),
        ["snapshot"] = record.Snapshot?.DeepClone(),
        ["recording"] = recording
    };
    private async Task ExpirePreparation(ExecutionRecord record)
    {
        await Task.Delay(TimeSpan.FromSeconds(30));
        lock (record.Gate)
        {
            if (record.State != "prepared" || record.Closed.Task.IsCompleted || record.StopReason is not null) return;
            record.StopReason = "prepare-expired";
        }
        await Stop(record, "prepare-expired");
    }
    private static async Task Send(ExecutionRecord record, string type, JsonElement payload)
    {
        await record.Input.WaitAsync();
        try
        {
            var message = new EngineEnvelope { ContractVersion = 1, MatchId = record.Request.MatchId, MessageId = Guid.NewGuid(), Type = type, Payload = payload };
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await record.Process!.StandardInput.BaseStream.WriteAsync(EngineFrameCodec.Encode(message), deadline.Token);
            await record.Process.StandardInput.BaseStream.FlushAsync(deadline.Token);
        }
        finally { record.Input.Release(); }
    }
    public async Task<ExecutionRecord> GetAsync(Guid id, CancellationToken token = default) =>
        await FindRecord(id, token) ?? throw new ServiceFault(404, "실행을 찾을 수 없습니다.");

    public ExecutionRecord Get(Guid id) => GetAsync(id).GetAwaiter().GetResult();
    public async Task<ExecutionRecord> Cancel(ExecutionRequest request, string reason, CancellationToken token)
    {
        ContractValidation.Execution(request, allowCSharpCandidate: true);
        if (!new[] { "user-stopped", "account-ended", "server-shutdown", "prepare-failed", "start-failed" }.Contains(reason)) throw new ServiceFault(400, "종료 사유를 확인하세요.");
        ExecutionRecord record;
        await admission.WaitAsync(token);
        try
        {
            if (quarantined.ContainsKey(request.MatchId))
                throw new ServiceFault(409, "복구 확인이 필요한 경기 ID입니다.", Protocol.ExecutionRecoveryQuarantinedCode);
            if (await FindRecord(request.MatchId, token, request) is { } existing)
            {
                if (existing.Fingerprint != Fingerprint(request)) throw new ServiceFault(409, "경기 ID와 요청 내용이 충돌합니다.");
                record = existing;
            }
            else
            {
                if (stopping) throw new ServiceFault(503, "취소 기록을 보관할 수 없습니다. 다시 시도하세요.");
                await CheckRequestIdentity(request, token, fencing: true);
                record = new ExecutionRecord { Request = request, Fingerprint = Fingerprint(request), State = "closed", StopReason = reason };
                record.Result = Failure(record, reason, new JsonObject { ["status"] = "failed", ["key"] = request.MatchId.ToString(), ["durableThroughSeq"] = 0 });
                record.Result["outcome"] = "aborted";
                record.Prepared.TrySetResult(); record.Closed.TrySetResult();
                // Persist before confirming cancellation. A delayed Accept must see
                // this same terminal identity after a service restart as well.
                Directory.CreateDirectory(DirectoryFor(request.MatchId));
                if (ingestion is not null)
                    await AtomicFile.Json(Path.Combine(DirectoryFor(request.MatchId), GameRecordIngestion.Marker), new JsonObject { ["version"] = 1 });
                await AtomicFile.Json(Path.Combine(DirectoryFor(request.MatchId), "request.json"), JsonSerializer.SerializeToNode(request, Protocol.JsonOptions)!);
                // A tournament fence for a lost manager entry must preserve a
                // completed private result that survived the original host.
                if (request.Tournament is not null)
                    await TryRecoverPrivate(record, MissingRecording(request.MatchId), token);
                records[request.MatchId] = record;
                RememberRequest(request);
                ingestion?.Track(request, record.CreatedAt);
                ingestion?.Terminal(request.MatchId, record.Result);
                if (!await PersistTerminal(record))
                    throw new ServiceFault(503, "종료 상태 저장을 재시도하고 있습니다.");
                ReleaseCompletedRecord(record);
                waitingOfficialAdmissions.Remove(request.MatchId);
                return record;
            }
            waitingOfficialAdmissions.Remove(request.MatchId);
        }
        finally { admission.Release(); }
        await Stop(record, reason);
        return record;
    }
    public JsonObject View(ExecutionRecord record,bool finalizedOnly=true)
    {
        lock (record.Gate) return new JsonObject
        {
            ["id"] = record.Request.MatchId.ToString(),
            ["state"] = record.State,
            ["preparedPlayers"] = record.State == "prepared" ? record.PreparedPlayers?.DeepClone() : null,
            ["snapshot"] = record.Snapshot?.DeepClone(),
            ["result"] = !finalizedOnly||record.Closed.Task.IsCompletedSuccessfully?record.Result?.DeepClone():null,
            ["resultFinalized"] = record.Closed.Task.IsCompletedSuccessfully,
            ["acknowledged"] = record.Acknowledged,
            ["enginePid"] = record.EnginePid,
            ["privateCleanupPending"] = record.PrivateCleanupPending,
            ["resourceUsage"] = record.ResourceUsage is null ? null : JsonSerializer.SerializeToNode(record.ResourceUsage, Protocol.JsonOptions)
        };
    }
    public async Task Start(ExecutionRecord record)
    {
        lock (record.Gate)
        {
            if (record.State == "running") return;
            if (record.State != "prepared" || record.StopReason is not null) throw new ServiceFault(409, "준비된 실행만 시작할 수 있습니다.");
            record.State = "running";
        }
        try { await Send(record, "start", JsonSerializer.SerializeToElement(new StartPayload(Guid.NewGuid()), Protocol.JsonOptions)); }
        catch { await Stop(record, "start-failed"); throw; }
    }
    public async Task Stop(ExecutionRecord record, string reason)
    {
        if (record.Closed.Task.IsCompleted) return;
        lock (record.Gate) reason = record.StopReason ??= reason;
        record.Preparation.Cancel();
        try { if (record.Process is { HasExited: false }) await Send(record, "stop", JsonSerializer.SerializeToElement(new StopPayload(Guid.NewGuid(), reason), Protocol.JsonOptions)); }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException) { }
        try { await record.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { try { record.Process?.Kill(true); } catch (InvalidOperationException) { } await record.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
    }
    public async Task Acknowledge(Guid id, ResultAcknowledgement acknowledgement)
    {
        var record = await GetAsync(id);
        if (record.State == "cleanup-unconfirmed") throw new ServiceFault(503, "실행 자원 정리를 확인하지 못했습니다.");
        try { await record.Closed.Task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { throw new ServiceFault(503, "실행 자원 정리를 기다리고 있습니다."); }
        if (acknowledgement.MatchId != id || acknowledgement.ResultVersion != 1) throw new ServiceFault(409, "결과 버전이 일치하지 않습니다.");
        record.Acknowledged = true;
        if (!File.Exists(Path.Combine(DirectoryFor(id), "request.json")))
            await AtomicFile.Json(Path.Combine(DirectoryFor(id), "request.json"), JsonSerializer.SerializeToNode(record.Request, Protocol.JsonOptions)!);
        await Persist(record);
        ReleaseCompletedRecord(record);
    }
    private async Task Persist(ExecutionRecord record)
    {
        await record.Persistence.WaitAsync();
        try { await AtomicFile.Json(Path.Combine(DirectoryFor(record.Request.MatchId), "status.json"), View(record,finalizedOnly:false)); }
        finally { record.Persistence.Release(); }
    }
    private async Task<bool> PersistTerminal(ExecutionRecord record)
    {
        try
        {
            await Persist(record);
            pendingPersistence.TryRemove(record.Request.MatchId, out _);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            pendingPersistence[record.Request.MatchId] = 0;
            logger?.LogWarning("Game {Id} public status persistence will retry ({ErrorType}).", record.Request.MatchId, error.GetType().Name);
            return false;
        }
    }
    private void MarkPrivateCleanup(ExecutionRecord record, bool pending)
    {
        lock (record.Gate) record.PrivateCleanupPending = pending;
        if (pending) privateCleanup[record.Request.MatchId] = 0; else privateCleanup.TryRemove(record.Request.MatchId, out _);
    }
    private void TryPrivateCleanup(ExecutionRecord record)
    {
        var directory = DirectoryFor(record.Request.MatchId);
        try
        {
            File.Delete(Path.Combine(directory, "csharp-runners.private.json"));
            var sourceDirectory = Path.Combine(directory, "sources");
            if (Directory.Exists(sourceDirectory))
                foreach (var player in record.Request.Participants)
                    File.Delete(Path.Combine(sourceDirectory, player.Source.SourceKey + ".js"));
            MarkPrivateCleanup(record, false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { MarkPrivateCleanup(record, true); }
    }
    private async Task RetryPrivateCleanup(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
                foreach (var id in privateCleanup.Keys.Concat(pendingPersistence.Keys).Distinct())
                {
                    if (!records.TryGetValue(id, out var record)) continue;
                    if (record.Closed.Task.IsCompletedSuccessfully && privateCleanup.ContainsKey(id))
                        TryPrivateCleanup(record);
                    if (record.Closed.Task.IsCompletedSuccessfully || pendingPersistence.ContainsKey(id))
                        if (await PersistTerminal(record)) ReleaseCompletedRecord(record);
                }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
    public async Task<JsonObject> Validate(ValidationRequest request, CancellationToken token)
    {
        if (stopping || request.RequestId == Guid.Empty || request.Scope is null || request.Source is null || request.Scope.SubjectId == Guid.Empty || request.Scope.Kind is not ("user" or "guest")) throw new ServiceFault(400, "검사 요청을 확인하세요.");
        if (request.Language is not ("javascript" or "csharp") || request.Source.SourceKey == Guid.Empty || request.Source.ByteLength < 0 || !CSharpArtifactKeys.Valid(request.Source.Sha256)) throw new ServiceFault(400, "검사 언어·코드 참조를 확인하세요.");
        if (request.Language == "javascript") languages.Require(request.Language, request.Scope.Kind == "user");
        if (request.Language == "csharp" && (csharp is null || request.Scope.Kind != "user")) throw new ServiceFault(503, "C# 후보 검사가 활성화되지 않았습니다.");
        await admission.WaitAsync(token);
        try
        {
            if (HasWaitingOfficialAdmission()) throw new ServiceFault(429, "공식 대회 경기가 실행 자원을 기다리고 있습니다.");
        }
        finally { admission.Release(); }
        var owner = request.Scope.Kind + request.Scope.SubjectId;
        if (!validating.TryAdd(owner, 0)) throw new ServiceFault(429, "코드 검사가 진행 중입니다.");
        try { if (!await validations.WaitAsync(0, token)) throw new ServiceFault(429, "검사 한도에 도달했습니다."); }
        catch { validating.TryRemove(owner, out _); throw; }
        var directory = Path.Combine(settings.ExecutionRoot, "validations", request.RequestId.ToString());
        IExecutionResourceGroup? resourceGroup = null;
        var resourcesReleased = false;
        try
        {
            if (request.Language == "csharp")
            {
                await CopySource(request.Source, directory, token);
                return await csharp!.Validate(request.Scope, request.Source, Path.Combine(directory, request.Source.SourceKey + ".js"), token);
            }
            resourceGroup = resources.Reserve(resourceSettings.Validation);
            await CopySource(request.Source, directory, token);
            var info = StartInfo("validation-host.js", directory); info.ArgumentList.Add(request.Source.SourceKey.ToString());
            info.Environment["COINHUNTER_REQUIRE_RESOURCE_GATE"] = "1";
            using var process = new Process { StartInfo = info }; process.Start();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(35));
            try
            {
                resourceGroup.Assign(process);
                await process.StandardInput.WriteLineAsync("start"); process.StandardInput.Close();
                _ = DiscardDiagnostics(process.StandardError);
                var output = await ReadBounded(process.StandardOutput, 262144, timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                return JsonNode.Parse(output)!.AsObject();
            }
            finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
        }
        finally
        {
            try { if (resourceGroup is not null) { resourceGroup.Dispose(); resourcesReleased = true; } }
            finally
            {
                if (resourceGroup is null || resourcesReleased)
                {
                    try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
                    finally { validations.Release(); validating.TryRemove(owner, out _); }
                }
            }
        }
    }
    private static async Task<string> ReadBounded(StreamReader reader, int limit, CancellationToken token)
    {
        var result = new System.Text.StringBuilder(); var buffer = new char[8192];
        while (true) { var count = await reader.ReadAsync(buffer, token); if (count == 0) break; if (result.Length + count > limit) throw new IOException("Validation output too large."); result.Append(buffer, 0, count); }
        return result.ToString();
    }
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        stopping = true;
        try { await Task.WhenAll(records.Values.Where(record => !record.Closed.Task.IsCompleted).Select(record => Stop(record, "server-shutdown"))); }
        finally { maintenanceStop.Cancel(); await maintenance; }
    }
    public void Dispose() { maintenanceStop.Cancel(); maintenance.GetAwaiter().GetResult(); lease.Dispose(); admission.Dispose(); validations.Dispose(); foreach (var record in records.Values) record.Process?.Dispose(); }
}
