using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using CoinHunter.Contracts;

namespace CoinHunter.CSharp.Analysis;

public sealed record CandidateCall(Guid InstanceId, long CallId, int ProcessId, string Status, object? Value,
    double BudgetMs, double ElapsedMs, bool DeadlineReached, bool ExecutionSettled, int? Line, int? Column, string? ErrorType, string? LimitCode = null, string? DiagnosticCode = null)
{
    public double InputPreparationMs { get; init; }
    public OfficialCallTiming? OfficialCall { get; init; }
    public string[] Logs { get; init; } = [];
    public int DroppedLogs { get; init; }
    public CSharpCallMemoryObservation? ExperimentalMemory { get; init; }
    public CSharpCallResources? Resources { get; init; }
    public bool ReuseAllowed { get; init; }
    public bool CleanupInterrupted { get; init; }
    public int? LastGuardLine { get; init; }
    public int? LastGuardColumn { get; init; }
    public string? ErrorMessage { get; init; }
}

// Experimental C2 host only. Caller must place analysis/compilation/loading in
// an OS-limited process. This class is not registered as a production runner.
public sealed class CSharpCandidate : IDisposable
{
    private AssemblyLoadContext? context;
    private Type? type;
    private object? player;
    private Action<int,int,int>? initialize;
    private Func<string>? getName;
    private Func<int[],int,int[],int>? moveNext;
    private readonly object gate = new();
    private long callId;
    private bool disposed, faulted, constructed, initialized;
    public Guid InstanceId { get; } = Guid.NewGuid();
    public AnalysisResult Analysis { get; }
    public IReadOnlyList<GuardSite> GuardSites { get; }
    public const string GuardVersion = "c2-poll-syntax-v7";
    public string RuntimeGuardVersion=>CSharpProfiles.Guard(Analysis.Profile);
    internal CSharpCallResourcePolicy? ResourcePolicy { get; set; }
    internal Action<long, BudgetScope>? CallStarted { get; set; }
    internal TimeProvider CallClock { get; set; } = TimeProvider.System;
    // Opt-in candidate memory window only; default game/preflight leave it unset.
    internal long? ExperimentalAllocationBudgetBytes { get; set; }
    internal long? ExperimentalProcessAllocationBudgetBytes { get; set; }
    internal void InvalidateAfterEnvironmentFailure(){lock(gate)faulted=true;}
    public static CSharpCandidate Prepare(string source, CancellationToken cancellationToken = default,string profile=CSharpProfiles.Restricted) => new(CandidateCompiler.Compile(source,cancellationToken,profile));
    private CSharpCandidate(CandidateImage image)
    {
        Analysis=image.Analysis;GuardSites=image.GuardSites.Select(s=>new GuardSite(s.Kind,s.Line,s.Column)).ToArray();
        if(CSharpProfiles.Resettable(Analysis.Profile))ResourcePolicy=CSharpCallResourcePolicy.Foundations;
        context = new AssemblyLoadContext("candidate-" + InstanceId, isCollectible: true);
        try
        {
            using var bytes = new MemoryStream(image.Dll, writable: false);
            type = context.LoadFromStream(bytes).GetTypes().Single(candidate =>
                candidate is { IsClass: true, IsPublic: true, IsGenericType: false } && candidate.Name == "Player" &&
                !typeof(Delegate).IsAssignableFrom(candidate));
        }
        catch { context.Unload(); throw; }
    }
    public static CSharpCandidate LoadPrepared(CSharpArtifactManifest manifest,byte[] dll,string expectedProfile=CSharpProfiles.Restricted)
    {
        var toolchain=CandidateCompiler.Describe(expectedProfile);
        if(manifest.Schema!=2||!CSharpArtifactKeys.Valid(manifest.SourceHash)||manifest.GuardSites is null||manifest.Toolchain is null||manifest.Toolchain.Key!=toolchain.Key||manifest.Toolchain.Profile!=expectedProfile||manifest.Key!=CSharpArtifactKeys.Build(manifest.SourceHash,toolchain.Key)||manifest.DllBytes!=dll.LongLength||manifest.DllHash!=CSharpArtifactKeys.Hash(dll))throw new InvalidDataException("Prepared artifact mismatch.");
        using(var bytes=new MemoryStream(dll,false))CSharpArtifactIntegrity.Validate(manifest,bytes);
        var analysis=new AnalysisResult(manifest.SourceHash,toolchain.Profile,true,false,manifest.Inspection!.Diagnostics.Select(d=>new PolicyDiagnostic(d.Code,d.Message,d.Line??1,d.Column??1){Severity=d.Severity,Category=d.Category}).ToArray()){CompilationChecked=true,PolicyChecked=true};
        return new CSharpCandidate(new CandidateImage(analysis,toolchain,manifest.Key,dll,manifest.GuardSites,manifest.SourceMap!));
    }
    // Direct synchronous invocation: no Task timeout pretending to stop execution.
    private CandidateCall Call(Func<object?> action, TimeSpan budget, bool preparation = false)
    {
        if (budget <= TimeSpan.Zero || budget > TimeSpan.FromMilliseconds(500)) throw new ArgumentOutOfRangeException(nameof(budget));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (faulted) throw new InvalidOperationException("Failed candidate cannot be reused.");
            var outcome = BudgetInvocation.Run(action, budget, scope =>
            {
                if(ResourcePolicy is { } policy)scope.ConfigureResources(policy);
                if(ExperimentalAllocationBudgetBytes is { } allocationBytes)scope.SetExperimentalAllocationBudget(allocationBytes);
                if(ExperimentalProcessAllocationBudgetBytes is { } processBytes)scope.SetExperimentalProcessAllocationBudget(processBytes);
                CallStarted?.Invoke(callId + 1, scope);
            });
            var scope = outcome.Scope; var error = outcome.Error;
            // A failed CLR type initializer stays poisoned for this assembly.
            // Keep that terminal condition even when its inner guard timed out.
            for(var original=outcome.InvocationError;original is not null;original=original.InnerException)
                if(original is TypeInitializationException){error=original;break;}
            if(error is CSharpGcWindowFailure memoryFailure){faulted=true;throw memoryFailure;}
            // A late normal return becomes timeout. Fatal errors below remain
            // terminal and cannot advertise a reusable timeout instance.
            var status = outcome.Status;
            if(scope.CleanupInterrupted){faulted=true;status="operation-limit";}
            if (error is OutOfMemoryException || error is not null && error is not BudgetExpiredException)
            {
                faulted = true;
                // A fatal error remains fatal even if its settlement crosses
                // the deadline; never advertise a reusable normal timeout.
                if(error is not BudgetStoppedException&&!scope.CleanupInterrupted)status=error is OperationLimitException?"operation-limit":error is InvalidPlayerNameException?"invalid-result":"exception";
            }
            if (preparation && status != "ok") faulted = true;
            return new(InstanceId, ++callId, Environment.ProcessId, status, outcome.Value,
                budget.TotalMilliseconds, scope.ElapsedMs, scope.Expired, true,
                error is null or BudgetExpiredException or BudgetStoppedException or OperationLimitException?scope.Line:null,
                error is null or BudgetExpiredException or BudgetStoppedException or OperationLimitException?scope.Column:null,
                error?.GetType().Name, scope.CleanupInterrupted?"interrupted-finally":error is TypeInitializationException?"type-initialization-failed":(error as OperationLimitException)?.Code, error is InvalidPlayerNameException ? "AR013" : null)
                { Logs=scope.Logs.ToArray(),DroppedLogs=scope.DroppedLogs,Resources=scope.Resources,ReuseAllowed=!faulted&&!scope.StopRequested,CleanupInterrupted=scope.CleanupInterrupted,LastGuardLine=scope.Line,LastGuardColumn=scope.Column,ErrorMessage=FailureMessage(error,status,scope.CleanupInterrupted) };
        }
    }
    private static string? FailureMessage(Exception? error,string status,bool interruptedFinally)=>interruptedFinally?
        "정리 코드(finally)가 중단되어 실행기를 재사용할 수 없습니다. finally의 작업량을 줄이세요.":error switch
    {
        TypeInitializationException=>"정적 필드 또는 정적 생성자 초기화에 실패했습니다. 초기화 작업과 반복 범위를 확인하세요. 이 실행기는 재사용할 수 없습니다.",
        IndexOutOfRangeException=>"배열 인덱스가 범위를 벗어났습니다. 배열 길이와 위치 계산을 확인하세요.",
        ArgumentOutOfRangeException=>"인자 또는 컬렉션 인덱스가 범위를 벗어났습니다. 크기와 인덱스를 확인하세요.",
        DivideByZeroException=>"0으로 나누는 연산이 발생했습니다. 나눗셈 전 분모를 확인하세요.",
        NullReferenceException=>"초기화되지 않은 객체에 접근했습니다. 필드와 지역 변수의 초기화를 확인하세요.",
        InvalidOperationException=>"알고리즘 실행 상태가 올바르지 않습니다. 빈 컬렉션 접근과 호출 순서를 확인하세요.",
        OutOfMemoryException=>"실행 메모리가 부족합니다. 배열·컬렉션 크기와 누적 보관량을 줄이세요.",
        OperationLimitException limit=>"실행 자원 한도를 넘었습니다 ("+limit.Code+"). 자료구조 크기·할당량·호출 깊이를 확인하세요.",
        InvalidPlayerNameException=>"GetName은 문자열을 반환해야 합니다.",
        BudgetExpiredException=>"호출 시간 제한을 초과했습니다. 반복·탐색 범위를 줄이세요.",
        BudgetStoppedException=>"실행 중지 요청으로 호출을 종료했습니다.",
        null when status=="timeout"=>"호출 시간 제한을 초과했습니다. 반복·탐색 범위를 줄이세요.",
        null=>null,
        _=>"알고리즘 호출에서 예외가 발생했습니다. 예외 종류와 Debug.Print 출력을 확인하세요."
    };
    public CandidateCall Construct()
    {
        lock (gate)
        {
            var result = Call(() =>
            {
                if (constructed) throw new InvalidOperationException("Already constructed.");
                player = Activator.CreateInstance(type!);
                const BindingFlags entryMethods = BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly;
                initialize=type!.GetMethod("Initialize", entryMethods)!.CreateDelegate<Action<int,int,int>>(player);
                getName=type.GetMethod("GetName", entryMethods)!.CreateDelegate<Func<string>>(player);
                moveNext=type.GetMethod("MoveNext", entryMethods)!.CreateDelegate<Func<int[],int,int[],int>>(player);
                constructed = true; return null;
            }, TimeSpan.FromMilliseconds(500), preparation: true);
            if (result.Status == "ok")
            {
                // Compile closed methods before publishing readiness. No extra
                // user invocation, state change or per-turn budget is consumed.
                const BindingFlags declared = BindingFlags.Instance | BindingFlags.Static |
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                foreach (var candidateType in type!.Assembly.GetTypes())
                {
                    if (candidateType.ContainsGenericParameters) continue;
                    foreach (var method in candidateType.GetMethods(declared).Cast<MethodBase>()
                        .Concat(candidateType.GetConstructors(declared)))
                    {
                        if (!method.ContainsGenericParameters && method.GetMethodBody() is not null)
                            RuntimeHelpers.PrepareMethod(method.MethodHandle);
                    }
                }
                RuntimeHelpers.PrepareDelegate(moveNext!);
            }
            return result;
        }
    }
    public CandidateCall Initialize(int number, int columns, int rows) => Call(() =>
    {
        if (!constructed || initialized) throw new InvalidOperationException("Invalid initialization state.");
        initialize!(number, columns, rows); initialized = true; return null;
    }, TimeSpan.FromMilliseconds(500), preparation: true);
    public CandidateCall GetName() => Call(() =>
    {
        if (!initialized) throw new InvalidOperationException("Not initialized.");
        var value=getName!();
        if(value is not string name)throw new InvalidPlayerNameException();
        // Match the existing JS 40 UTF-16 unit display limit. Keep empty/space
        // strings valid; avoid splitting a surrogate pair on truncation.
        if(name.Length<=40)return name;
        var length=char.IsHighSurrogate(name[39])&&char.IsLowSurrogate(name[40])?39:40;
        return name[..length];
    }, TimeSpan.FromMilliseconds(500), preparation:true);
    public CandidateCall MoveNext(int[] map, int position, int[] items, TimeSpan? budget = null)
    {
        // Owned input snapshots prepared outside the timed reflection/user call.
        var before=System.Diagnostics.Stopwatch.GetTimestamp();
        var mapCopy = (int[])map.Clone(); var itemCopy = (int[])items.Clone();
        var inputMs=System.Diagnostics.Stopwatch.GetElapsedTime(before).TotalMilliseconds;
        var clock = CallClock;
        long? started = null, ended = null;
        var result = Call(() =>
        {
            if (!initialized) throw new InvalidOperationException("Not initialized.");
            int direction;
            started = clock.GetTimestamp();
            try { direction = moveNext!(mapCopy, position, itemCopy); }
            finally { ended = clock.GetTimestamp(); }
            return direction;
        }, budget ?? TimeSpan.FromMilliseconds(500));
        long? elapsedNs = started.HasValue && ended.HasValue
            ? (long)((Int128)(ended.Value - started.Value) * 1_000_000_000 / clock.TimestampFrequency)
            : null;
        result = result with { InputPreparationMs = inputMs, OfficialCall = new(started.HasValue, elapsedNs, clock.TimestampFrequency) };
        return result.Status == "ok" && result.Value is not (int and >= -1 and <= 3)
            ? result with { Status = "invalid-result", Value = null,ErrorMessage="MoveNext는 -1, 0, 1, 2, 3 중 하나를 반환해야 합니다." } : result;
    }
    public void Dispose()
    {
        lock (gate) { if (disposed) return; disposed = true; initialize=null;getName=null;moveNext=null;player = null; type = null; context!.Unload(); context = null; }
    }
}
