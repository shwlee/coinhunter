using System.Diagnostics;
using System.Text;
using System.Text.Json;
using CoinHunter.Contracts;
using CoinHunter.CSharp.Analysis;
using CoinHunter.Infrastructure.Execution;
using CoinHunter.Infrastructure.Resources;
using Microsoft.Extensions.Configuration;

internal static class CSharpPolicyFoundationChecks
{
    private const string Profile=CSharpProfiles.Foundations;
    private static string Source(string body,string members="",string helpers="")=>"using System;public class Player {"+members+" public void Initialize(int n,int c,int r){} public string GetName(){return \"후보\";} public int MoveNext(int[] map,int position,int[] items){"+body+"}}"+helpers;
    private static string Host(string root)
    {
        var tests=Path.GetDirectoryName(typeof(CSharpPolicyFoundationChecks).Assembly.Location)!;
        var bin=Directory.GetParent(Directory.GetParent(tests)!.FullName)!.FullName;
        var host=Path.Combine(bin,"CoinHunter.CSharp.Host/debug/CoinHunter.CSharp.Host.dll");
        return File.Exists(host)?host:Path.Combine(root,"backend/src/CoinHunter.CSharp.Host/bin/Debug/net10.0/CoinHunter.CSharp.Host.dll");
    }
    public static async Task Run(string root)
    {
        var resources=new ExecutionResources(new ExecutionResourceSettings(new ConfigurationBuilder().Build()));
        using(var group=resources.Reserve(new ResourceProfile("policy-foundations",1536L*1024*1024,OperatingSystem.IsWindows()?2:128,10000)))
        {
            var info=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true};
            CSharpHostChecks.RestrictEnvironment(info);
            if(Path.GetFileNameWithoutExtension(Environment.ProcessPath)=="dotnet")info.ArgumentList.Add(typeof(CSharpPolicyFoundationChecks).Assembly.Location);
            info.ArgumentList.Add(root);info.ArgumentList.Add("csharp-policy-foundations-child");
            using var process=new Process{StartInfo=info};process.Start();
            try
            {
                group.Assign(process);var output=process.StandardOutput.ReadToEndAsync();var errors=process.StandardError.ReadToEndAsync();
                await process.StandardInput.WriteLineAsync("go");process.StandardInput.Close();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120));
                if(process.ExitCode!=0)throw new Exception(await errors);
                var report=await output;await File.WriteAllTextAsync(Path.Combine(root,"artifacts/csharp-policy-foundations-guards.json"),report);
                Console.WriteLine("C# policy foundation guards: "+JsonDocument.Parse(report).RootElement.GetProperty("checks").GetArrayLength()+" passed in OS-limited child.");
            }
            finally{using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));await group.TerminateAndDrain(timeout.Token);}
        }
        await Prepared(root,resources);
        var limits=await ResourceChecks.Run(root);
        await File.WriteAllTextAsync(Path.Combine(root,"artifacts/csharp-policy-foundations-resources.json"),JsonSerializer.Serialize(new{checks=limits,os=System.Runtime.InteropServices.RuntimeInformation.OSDescription,nativeMemoryLimit=true,descendantDrain=true,processLimit=true,aggregateCpuAndMemory=true}));
    }
    public static void Child(string root)
    {
        if(Console.ReadLine()!="go")throw new Exception("Resource gate closed.");
        var checks=new List<string>();
        void Assert(bool success,string label){if(!success)throw new Exception(label);checks.Add(label);}
        using(var contract=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"backend/contracts/csharp-policy-foundations-v1.json"))))
        {
            var spec=contract.RootElement;var policy=spec.GetProperty("resourcePolicy");
            Assert(spec.GetProperty("profile").GetString()==Profile&&spec.GetProperty("guardVersion").GetString()==CSharpProfiles.Guard(Profile)&&!spec.GetProperty("executionAllowed").GetBoolean()&&policy.GetProperty("softWarningBytes").GetInt64()==CSharpCallResourcePolicy.Foundations.SoftWarningBytes&&policy.GetProperty("hardAllocationBytes").GetInt64()==CSharpCallResourcePolicy.Foundations.HardAllocationBytes&&policy.GetProperty("maximumCallDepth").GetInt32()==CSharpCallResourcePolicy.Foundations.MaximumCallDepth,"versioned policy contract agrees with implementation");
        }
        CSharpCandidate Ready(string source)
        {
            var analysis=PlayerAnalyzer.Analyze(source,profile:Profile);
            if(!analysis.StaticPassed)throw new Exception(JsonSerializer.Serialize(analysis));
            var candidate=CSharpCandidate.Prepare(source,profile:Profile);
            var a=candidate.Construct();var b=a.Status=="ok"?candidate.Initialize(0,3,3):a;
            if(a.Status!="ok"||b.Status!="ok")throw new Exception("Preparation "+JsonSerializer.Serialize(b));
            return candidate;
        }
        CandidateCall Move(CSharpCandidate candidate,int position=0)=>candidate.MoveNext(new int[9],position,[-1,-1,-1,-1]);
        void Execute(string label,string body,string members="",string helpers="",int expected=3)
        {using var candidate=Ready(Source(body,members,helpers));var call=Move(candidate);Assert(call.Status=="ok"&&(int?)call.Value==expected,label+": "+JsonSerializer.Serialize(call));}
        var plain=Source("return 3;");
        var report=PlayerAnalyzer.Analyze(plain,profile:Profile).Inspection;
        Assert(report.CanPrepare&&!report.ExecutionAllowed&&report.Admission=="requires-reset-support"&&report.SampleExecution=="not-run","candidate preparation never grants execution");
        var syntax=PlayerAnalyzer.Analyze("public class {",profile:Profile).Inspection;
        Assert(syntax.Compilation=="failed"&&!syntax.CanPrepare,"syntax failure distinct from untested samples");
        var unsupported=PlayerAnalyzer.Analyze(Source("return 3;","public System.Type value;"),profile:Profile).Inspection;
        Assert(!unsupported.CanPrepare&&unsupported.Diagnostics.Any(d=>d.Category=="unsupported"),"unsupported remains blocked");
        foreach(var banned in new[]{Source("System.Threading.Thread.Sleep(1);return 3;"),Source("return System.Environment.ProcessorCount;"),Source("return 3;","~Player(){}"),Source("return 3;","int __ch_state;"),Source("return 3;",helpers:"class System {}"),Source("return 3;",helpers:"class CoinHunter {}"),Source("return 3;",helpers:"public struct System {public int X;}"),Source("return 3;",helpers:"public struct CoinHunter {public int X;}")})
        {var result=PlayerAnalyzer.Analyze(banned,profile:Profile);Assert(!result.StaticPassed&&result.Diagnostics.Any(d=>d.Category=="essential"),"essential restriction "+checks.Count);}
        foreach(var bypass in new[]{Source("Action f=GC.Collect;f();return 3;"),"using System.Collections.Generic;"+Source("var l=new List<int>();Action<int> add=l.Add;add(1);return 3;")})
            Assert(!PlayerAnalyzer.Analyze(bypass,profile:Profile).StaticPassed,"unguarded external method-group reference denied "+checks.Count);
        Execute("constructors helper class and property", "var n=new Node(2);n.Value=n.Value+1;return n.Value;",helpers:"class Node {int x;public Node(int v){x=v;}public int Value{get{return x;}set{x=value;}}}");
        Execute("static initialization and arrow property", "return Helper.Value;",helpers:"class Helper {static int x=Build();static int Build(){return 3;}public static int Value=>x;}");
        Execute("lambda callback body", "Func<int,int> f=x=>x+1;return f(2);");
        Execute("anonymous delegate", "Func<int> f=delegate {return 3;};return f();");
        Execute("local recursive function", "int F(int n){if(n==0)return 3;return F(n-1);}return F(5);");
        Execute("goto finite branch", "int n=0;again:n++;if(n<3)goto again;return n;");
        Execute("normal catch filter and finally", "int n=0;try{throw new InvalidOperationException();}catch(Exception e) when(e.Message.Length>0){n=2;}finally{n++;}return n;");
        Execute("throw expression helper", "try{return Bad();}catch(Exception){return 3;}","int Bad()=>throw new InvalidOperationException();");
        foreach(var identifier in new[]{"@event","@class","@return","@변수"})
            Execute("escaped catch identifier "+identifier,"try{throw new Exception();}catch(Exception "+identifier+") when("+identifier+".Message.Length>0){return 3;}");
        Execute("automatic property and instance initializer", "return Value;","public int Value {get;set;}=Build();int BuildValue;static int Build(){return 3;}");
        using(var candidate=CSharpCandidate.Prepare(Source("return 3;","public Player(){while(true){}}"),profile:Profile))
        {var call=candidate.Construct();Assert(call.Status=="timeout"&&!call.ReuseAllowed,"failed constructor is preparation failure, never reusable");}
        using(var candidate=Ready(Source("try{while(true){}}catch(Exception){return 3;}")))
        {candidate.CallStarted=(_,scope)=>scope.RequestStop();var call=Move(candidate);Assert(call.Status=="cancelled"&&call.ExecutionSettled&&!call.ReuseAllowed,"explicit stop cannot be converted into a user result");}
        foreach(var fixture in new[]{
            ("loop","while(true){}", ""),
            ("goto","again:goto again;", ""),
            ("lambda","Func<int> f=()=>{while(true){}};return f();", ""),
            ("local function","int F(){while(true){}}return F();", ""),
            ("property","return Value;", "int Value{get{while(true){}}}"),
            ("constructor","var p=new Node();return 3;", "")})
        {
            using var candidate=Ready(Source(fixture.Item2,fixture.Item3,fixture.Item1=="constructor"?"class Node {public Node(){while(true){}}}":""));
            var call=Move(candidate);Assert(call.Status=="timeout"&&call.ExecutionSettled&&call.ElapsedMs<2000&&call.ReuseAllowed,"bounded "+fixture.Item1);
        }
        foreach(var body in new[]{"try{while(true){}}catch(Exception){return 3;}","try{while(true){}}catch{return 3;}","try{while(true){}}catch(Exception e) when(Filter()){return 3;}"})
        {using var candidate=Ready(Source(body,"bool Filter(){while(true){}}"));var call=Move(candidate);Assert(call.Status=="timeout"&&call.Value is null,"abort cannot be swallowed "+checks.Count);}
        using(var candidate=Ready(Source("if(position==0){try{throw new InvalidOperationException();}catch(Exception) when(Filter()){return 3;}}return 3;","bool Filter(){while(true){}}")))
        {var call=Move(candidate);Assert(call.Status=="timeout"&&call.ReuseAllowed,"timeout in exception filter propagates through latch");}
        foreach(var body in new[]{"try{while(true){}}finally{position++;}","try{return 3;}finally{while(true){}}"})
        {
            using var candidate=Ready(Source(body));var call=Move(candidate);Assert(call.Status=="operation-limit"&&call.LimitCode=="interrupted-finally"&&!call.ReuseAllowed,"interrupted cleanup terminal "+checks.Count);
            try{Move(candidate);throw new Exception("Reused terminal candidate.");}catch(InvalidOperationException){checks.Add("terminal candidate rejects reuse");}
        }
        using(var candidate=Ready(Source("if(position==0)return Recurse();return 3;","int Recurse(){return Recurse();}")))
        {var call=Move(candidate);Assert(call.Status=="operation-limit"&&call.LimitCode=="call-depth"&&!call.ReuseAllowed&&call.Resources?.PeakCallDepth==128,"recursion bounded before stack exhaustion");}
        using(var candidate=Ready(Source("turn++;if(position==0)while(true){}return turn%4;","int turn;")))
        {var first=Move(candidate);var next=Move(candidate,1);Assert(first.Status=="timeout"&&first.ReuseAllowed&&next.Status=="ok"&&(int?)next.Value==2&&first.InstanceId==next.InstanceId,"settled timeout retains mutable instance state");}
        foreach(var helper in new[]{"class Helper {static Helper(){while(true){}} public static int Value=>3;}","class Helper {public static int Value=Build();static int Build(){while(true){}}}"})
        {
            using var candidate=Ready(Source("return Helper.Value;",helpers:helper));var call=Move(candidate);
            Assert(call.Status=="exception"&&call.DeadlineReached&&call.ErrorType=="TypeInitializationException"&&call.LimitCode=="type-initialization-failed"&&!call.ReuseAllowed&&call.ErrorMessage?.Contains("초기화")==true,"poisoned static initialization is terminal on first call "+checks.Count);
            try{Move(candidate);throw new Exception("Poisoned initializer was reused.");}catch(InvalidOperationException){checks.Add("poisoned initializer rejects second call");}
        }
        using(var candidate=Ready(Source("var a=new int[20000];return 3;")))
        {candidate.ResourcePolicy=new(32768,1024*1024,32);var call=Move(candidate);Assert(call.Status=="ok"&&call.Resources is{AllocationWarning:true,ManagedAllocatedBytes:>=80000}&&call.ReuseAllowed,"soft allocation warning permits successful call");}
        using(var candidate=Ready(Source("try{var a=new int[20000];return 3;}catch(Exception){return 2;}")))
        {candidate.ResourcePolicy=new(32768,65536,32);var call=Move(candidate);Assert(call.Status=="operation-limit"&&call.LimitCode=="call-allocation-bytes"&&!call.ReuseAllowed,"hard allocation failure cannot be caught");}
        using(var candidate=Ready(Source("int total=0;for(int i=0;i<100;i++){var a=new int[2048];total+=a[0];}return total;")))
        {candidate.ResourcePolicy=new(32768,65536,32);var call=Move(candidate);Assert(call.Status=="operation-limit","cumulative temporary allocations count toward hard budget");}
        using(var candidate=Ready(Source("return map[100];")))
        {var call=Move(candidate);Assert(call.Status=="exception"&&call.Line is null&&call.LastGuardLine is not null&&!call.ReuseAllowed,"last guard is not falsely presented as exception location");}
        foreach(var code in new[]{Source("return 3;","public Player(){}"),Source("try{return 3;}catch(Exception){return 2;}"),Source("return Recurse();","int Recurse(){return Recurse();}")})
            Assert(!PlayerAnalyzer.Analyze(code).StaticPassed,"public restricted profile unchanged "+checks.Count);
        var original="// 원문과 주석 보존\r\n"+plain;var bytes=Encoding.UTF8.GetBytes(original);
        var image=CandidateCompiler.Compile(original,profile:Profile);var second=CandidateCompiler.Compile(original,profile:Profile);
        var manifest=new CSharpArtifactManifest(2,Guid.NewGuid(),image.Key,image.Analysis.SourceHash,CSharpArtifactKeys.Hash(image.Dll),image.Dll.Length,image.Toolchain,image.GuardSites){SourceMap=image.SourceMap,Inspection=image.Analysis.Inspection};
        image.SourceMap.Validate(image.Analysis.SourceHash,image.GuardSites);
        Assert(image.Analysis.SourceHash==CSharpArtifactKeys.Hash(bytes)&&image.Key==second.Key&&image.Dll.SequenceEqual(second.Dll)&&image.SourceMap.Digest()==second.SourceMap.Digest(),"repeat transformation starts from original and is deterministic");
        Assert(image.SourceMap.Ranges.All(r=>r.OriginalStart+r.OriginalLength<=original.Length&&r.Line>=2),"guard ranges map into original UTF-16 source");
        using(var loaded=CSharpCandidate.LoadPrepared(manifest,image.Dll,Profile))Assert(loaded.Construct().Status=="ok","origin-bound DLL loads");
        try{using var wrong=CSharpCandidate.LoadPrepared(manifest,image.Dll);throw new Exception("Candidate accepted as public profile.");}catch(InvalidDataException){checks.Add("candidate DLL denied by public loader");}
        var corrupted=manifest with{SourceMap=image.SourceMap with{GeneratedHash=new string('0',64)}};
        try{using var wrong=CSharpCandidate.LoadPrepared(corrupted,image.Dll,Profile);throw new Exception("Map tamper accepted.");}catch(InvalidDataException){checks.Add("mapping tamper rejected against DLL metadata");}
        var forged=manifest with{Inspection=manifest.Inspection! with{Admission="granted"}};
        try{using var wrong=CSharpCandidate.LoadPrepared(forged,image.Dll,Profile);throw new Exception("Inspection tamper accepted.");}catch(InvalidDataException){checks.Add("inspection tamper rejected against DLL metadata");}
        var many=Source(string.Concat(Enumerable.Range(0,500).Select(i=>$"int x{i}=System.Environment.TickCount;"))+"return 3;");
        var manyAnalysis=PlayerAnalyzer.Analyze(many);var bounded=manyAnalysis.Inspection;
        Assert(!bounded.CanPrepare&&bounded.Valid&&bounded.TotalDiagnostics==manyAnalysis.Diagnostics.Count&&bounded.Diagnostics.Length==20&&bounded.OmittedDiagnostics==bounded.TotalDiagnostics-20,"bounded report preserves complete error count and blocking state");
        Assert(JsonSerializer.Serialize(bounded)==JsonSerializer.Serialize(bounded.Bounded()),"diagnostic bound is idempotent");
        var longError=PlayerAnalyzer.Analyze(Source("return "+new string('가',600)+";")).Inspection;
        Assert(longError.TruncatedMessages>0&&longError.Diagnostics.All(d=>d.Message.Length<=160)&&longError.Valid&&!longError.CanPrepare,"long Unicode diagnostics remain bounded and marked truncated");
        Console.WriteLine(JsonSerializer.Serialize(new{version="policy-foundations-v1",profile=Profile,executionAllowed=false,checks}));
    }
    private static async Task Prepared(string root,ExecutionResources resources)
    {
        var checks=new List<string>();void Assert(bool value,string label){if(!value)throw new Exception(label);checks.Add(label);}
        var directory=Path.Combine(root,"artifacts","policy-foundations-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        var source=Path.Combine(directory,"source.cs");var code="// 한글 원문\r\n"+Source("turn++;if(position==0)while(true){}return turn%4;","int turn;");
        await File.WriteAllTextAsync(source,code,new UTF8Encoding(false));var original=await File.ReadAllBytesAsync(source);var hash=CSharpArtifactKeys.Hash(original);var owner=Guid.NewGuid();
        var limits=new CSharpPreparationLimits(new ResourceProfile("policy-prepare",768L*1024*1024,OperatingSystem.IsWindows()?2:128,10000),TimeSpan.FromSeconds(30),16*1024*1024,1024*1024,64*1024*1024){CompilationProfile=Profile};
        await using var store=new CSharpPreparationStore(Path.Combine(directory,"cache"),Host(root),resources,limits);
        var manager=new CSharpHostManager(resources);await manager.StartAsync(default);
        var watchdogs=new CSharpWatchdogs(TimeSpan.FromSeconds(20),TimeSpan.FromSeconds(2),TimeSpan.FromSeconds(2),TimeSpan.FromMilliseconds(100),TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(10));
        try
        {
            var build=await store.PrepareAsync(owner,source,hash);Assert(build.Status=="prepared"&&build.Inspection is{ExecutionAllowed:false,Admission:"requires-reset-support"},"OS-limited compiler creates internal candidate artifact only");
            Assert((await store.PrepareAsync(owner,source,hash)).CacheHit&&store.CompilationStarts==1,"candidate cache reuses derived build");
            Assert((await File.ReadAllBytesAsync(source)).SequenceEqual(original),"preparation leaves user source bytes intact");
            var launch=new CSharpPreparedLaunch(Host(root),owner,build.Key!,0,3,3,limits.Resources,watchdogs){CompilationProfile=Profile};
            try{await manager.CreatePreparedAsync(store,launch with{CompilationProfile=CSharpProfiles.Restricted});throw new Exception("Candidate game admission accepted.");}catch(InvalidDataException){checks.Add("public launch cannot consume candidate cache");}
            await using(var session=await manager.CreatePreparedAsync(store,launch))
            {
                var timeout=await session.MoveNextAsync(new int[9],0,[-1,-1,-1,-1]);var next=await session.MoveNextAsync(new int[9],1,[-1,-1,-1,-1]);
                Assert(timeout.Status=="timeout"&&next.Direction==2&&timeout.InstanceId==next.InstanceId&&next.Resources?.HardAllocationBytes==32L*1024*1024,"process IPC preserves settled timeout state and resource policy");
                Assert(!await store.EvictAsync(owner,build.Key!),"running artifact remains leased");
                Assert((await session.StopAsync()).CleanupConfirmed,"process exit and resource group drain confirmed");
            }
            var ledger=JsonSerializer.SerializeToElement(resources.Status);
            Assert(manager.ManagedCount==0&&ledger.GetProperty("reservedMemoryBytes").GetInt64()==0&&ledger.GetProperty("reservedProcesses").GetInt32()==0,"all process reservations reclaimed after confirmed close");
            Assert(await store.EvictAsync(owner,build.Key!),"derived artifact reclaimable after closure");
            Assert((await File.ReadAllBytesAsync(source)).SequenceEqual(original),"artifact eviction leaves original source intact");
            var failurePath=Path.Combine(directory,"allocation.cs");var failureCode=Source("for(int i=0;i<1000;i++){var a=new int[10000];}return 3;");await File.WriteAllTextAsync(failurePath,failureCode);
            var fastPath=Path.Combine(directory,"fast.cs");var fastCode=Source("return 3;");await File.WriteAllTextAsync(fastPath,fastCode);
            var failedLaunch=new CSharpHostLaunch(Host(root),failurePath,CSharpArtifactKeys.Hash(Encoding.UTF8.GetBytes(failureCode)),0,3,3,limits.Resources,watchdogs){CompilationProfile=Profile};
            await using(var failing=await manager.CreateAsync(failedLaunch))
            await using(var fast=await manager.CreateAsync(failedLaunch with{SourcePath=fastPath,SourceHash=CSharpArtifactKeys.Hash(Encoding.UTF8.GetBytes(fastCode))}))
            {
                var pending=failing.MoveNextAsync(new int[9],0,[-1,-1,-1,-1]);var other=await fast.MoveNextAsync(new int[9],0,[-1,-1,-1,-1]);var failed=await pending;
                Assert(failed.Status=="operation-limit"&&failed.LimitCode=="call-allocation-bytes"&&other.Direction==3,"hard allocation failure does not block another player process");
                Assert((await failing.StopAsync()).CleanupConfirmed,"terminal memory failure drains process group before release");
            }
            var fixturePath=Path.Combine(root,"backend/contracts/generated/algorithm-preflight.json");
            var ready=await store.PrepareAsync(owner,fastPath,CSharpArtifactKeys.Hash(Encoding.UTF8.GetBytes(fastCode)));
            var samples=await new CSharpArtifactPreflight(store,manager).CheckAsync(launch with{Key=ready.Key!},fixturePath);
            Assert(samples.Status=="passed"&&samples.CheckedCalls==36&&samples.Inspection is{SampleExecution:"passed",ExecutionAllowed:false,Admission:"requires-reset-support"},"36 successful sample calls never activate candidate gameplay");
            await using(var blocked=await manager.CreateAsync(failedLaunch with{SourcePath=fastPath,SourceHash=CSharpArtifactKeys.Hash(Encoding.UTF8.GetBytes(fastCode)),ProbeStall=-1}))
            {
                try{await blocked.MoveNextAsync(new int[9],0,[-1,-1,-1,-1]);throw new Exception("Noncooperative worker returned.");}
                catch(CSharpHostFailure e){Assert(e.Reason=="execution-unsettled"&&e.CleanupConfirmed,"independent watchdog kills a noncooperative worker and confirms drain");}
            }
            var many=Source(string.Concat(Enumerable.Range(0,500).Select(i=>$"int x{i}=System.Environment.TickCount;"))+"return 3;");
            var manyPath=Path.Combine(directory,"many-errors.cs");await File.WriteAllTextAsync(manyPath,many);
            var rejected=await store.PrepareAsync(owner,manyPath,CSharpArtifactKeys.Hash(Encoding.UTF8.GetBytes(many)));
            Assert(rejected.Status=="failed"&&rejected.Diagnostics.Length==20&&rejected.Inspection is{OmittedDiagnostics:>0,CanPrepare:false,Valid:true},"500-error source returns bounded compiler diagnostics instead of infrastructure failure");
            Assert(JsonSerializer.SerializeToUtf8Bytes(rejected).Length<65536&&(await File.ReadAllTextAsync(manyPath))==many,"diagnostic transport limit does not limit or modify original source");
            var logsPath=Path.Combine(directory,"logs.cs");var logsCode=Source("for(int i=0;i<30;i++)Debug.Print(\""+new string('가',1024)+"\");return map[map.Length];");await File.WriteAllTextAsync(logsPath,logsCode);
            var logsBuild=await store.PrepareAsync(owner,logsPath,CSharpArtifactKeys.Hash(Encoding.UTF8.GetBytes(logsCode)));
            var failureReport=await new CSharpArtifactPreflight(store,manager).CheckAsync(launch with{Key=logsBuild.Key!},fixturePath);
            Assert(failureReport.Status=="failed"&&failureReport.Diagnostic is{Line:null,Column:null,Phase:"moveNext",Runtime.ErrorType:"IndexOutOfRangeException",Runtime.LastGuardLine:>=1,Runtime.ReuseAllowed:false},"preflight preserves actual exception type and separate last guard location");
            var runtime=failureReport.Diagnostic!.Runtime!;
            Assert(runtime.Message?.Contains("인덱스")==true&&runtime.Valid&&runtime.Logs.Length==8&&runtime.Logs[0].Length==256&&runtime.DroppedLogs==22&&runtime.TruncatedLogs==8,"bounded Unicode Debug.Print output retains omission and truncation counts");
            var reports=new FileCSharpPreflightReportStore(Path.Combine(directory,"reports"));await reports.WriteAsync(failureReport);
            var reloaded=await reports.ReadAsync(owner,logsBuild.Key!,failureReport.FixtureHash);
            Assert(reloaded?.Diagnostic?.Runtime?.ErrorType=="IndexOutOfRangeException"&&JsonSerializer.SerializeToUtf8Bytes(reloaded).Length<65536,"runtime diagnostic round-trips through metadata store within size limit");
            foreach(var body in new[]{"Debug.Print(\"초기화 확인\");var a=new int[1];a[1]=0;","while(true){}"})
            {
                var initialization=Source("return 3;").Replace("public void Initialize(int n,int c,int r){}","public void Initialize(int n,int c,int r){"+body+"}");
                var path=Path.Combine(directory,"initialize-"+Guid.NewGuid().ToString("N")+".cs");await File.WriteAllTextAsync(path,initialization);
                var prepared=await store.PrepareAsync(owner,path,CSharpArtifactKeys.Hash(Encoding.UTF8.GetBytes(initialization)));
                var observed=await new CSharpArtifactPreflight(store,manager).CheckAsync(launch with{Key=prepared.Key!},fixturePath);
                Assert(observed.Status=="failed"&&observed.Diagnostic is{Phase:"initialize",Runtime.ReuseAllowed:false}&&observed.Diagnostic.Runtime.Message is not null,"initialization failure retains actionable preparation diagnostic "+checks.Count);
            }
            await CleanupFailure(root,resources,failedLaunch with{SourcePath=fastPath,SourceHash=CSharpArtifactKeys.Hash(Encoding.UTF8.GetBytes(fastCode))},checks);
        }
        finally{await manager.StopAsync(default);}
        await File.WriteAllTextAsync(Path.Combine(root,"artifacts/csharp-policy-foundations-preparation.json"),JsonSerializer.Serialize(new{checks}));
        Console.WriteLine("C# policy foundation preparation: "+checks.Count+" passed.");
    }
    private sealed class FailedDrain(IExecutionResourceGroup inner):IExecutionResourceGroup
    {
        public IExecutionResourceGroup CreateChild(ResourceProfile profile)=>this;
        public void Assign(Process process)=>inner.Assign(process);
        public ResourceObservation Observe()=>inner.Observe();
        public Task TerminateAndDrain(CancellationToken token=default)=>throw new IOException("injected drain failure");
        public void Dispose()=>throw new Exception("Unconfirmed reservation must not be disposed.");
    }
    private static async Task CleanupFailure(string root,ExecutionResources ledger,CSharpHostLaunch launch,List<string> checks)
    {
        var group=ledger.Reserve(launch.Resources);var wrapper=new FailedDrain(group);var manager=new CSharpHostManager(ledger);
        try
        {
            var session=await manager.CreateAsync(launch with{ParentResources=wrapper});
            var closed=await session.StopAsync();var held=JsonSerializer.SerializeToElement(ledger.Status);
            if(closed.CleanupConfirmed||session.State!="cleanup-unconfirmed"||manager.ManagedCount!=1||held.GetProperty("reservedProcesses").GetInt32()==0)throw new Exception("Unconfirmed cleanup released reservation.");
            checks.Add("unconfirmed drain preserves manager ownership and resource reservation");
            try{await manager.CreateAsync(launch);throw new Exception("Admitted work after cleanup failure.");}
            catch(CSharpHostFailure e)when(e.Reason=="operator-recovery-required"){checks.Add("unconfirmed cleanup blocks further admission");}
        }
        finally
        {
            // Trusted test operator recovery; this manager is discarded, never
            // presented as a recovered live service or an automatic reset.
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(10));await group.TerminateAndDrain(timeout.Token);group.Dispose();
        }
        var released=JsonSerializer.SerializeToElement(ledger.Status);
        if(released.GetProperty("reservedProcesses").GetInt32()!=0)throw new Exception("Operator fixture left resource reservations.");
        checks.Add("explicit test operator drain releases held reservation");
    }
}
