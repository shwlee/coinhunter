using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.CSharp.Analysis;
using CoinHunter.Execution.Host.Services;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Execution;
using CoinHunter.Infrastructure.Resources;
using CoinHunter.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;

internal static class CSharpPolicyAcceptanceChecks
{
    public static async Task Run(string root)
    {
        var checks=new List<string>();void Check(bool ok,string label){if(!ok)throw new Exception(label);checks.Add(label);}
        var directory=Path.Combine(root,"artifacts","csharp-policy-acceptance-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        var tests=Path.GetDirectoryName(typeof(CSharpPolicyAcceptanceChecks).Assembly.Location)!;var bin=Directory.GetParent(Directory.GetParent(tests)!.FullName)!.FullName;
        var host=Path.Combine(bin,"CoinHunter.CSharp.Host/debug/CoinHunter.CSharp.Host.dll");
        if (!File.Exists(host)) host = Path.Combine(root, "src/CoinHunter.CSharp.Host/bin/Debug/net10.0/CoinHunter.CSharp.Host.dll");
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["Backend:Root"]=root,["Backend:DataRoot"]=Path.Combine(directory,"operations"),["Backend:ExchangeRoot"]=Path.Combine(directory,"exchange"),["Backend:ExecutionRoot"]=Path.Combine(directory,"execution"),
            ["Backend:CSharpValidation:Enabled"]="true",["Backend:CSharpValidation:HostAssembly"]=host,["Backend:Languages:CSharpBetaEnabled"]="true",["Backend:Languages:CSharpPolicyEnabled"]="true"
        }).Build();
        var settings=new StorageSettings(config);var content=new GameContent(settings);var limits=new ExecutionResourceSettings(config);var resources=new ExecutionResources(limits);var hosts=new CSharpHostManager(resources);
        await hosts.StartAsync(default);await using var validation=new CSharpValidationService(settings,content,resources,hosts,config);using var execution=new ExecutionManager(settings,content,resources,limits,validation,config);
        await execution.StartAsync(default);await validation.StartAsync(default);
        var exchange=new FileSourceStore(settings.ExchangeRoot);var owner=Guid.NewGuid();var scope=new ExecutionScope{Kind="user",SubjectId=owner};
        string Code(string body,string members="",string helpers="")=>"using System;using System.Collections.Generic;public class Player{"+members+"public void Initialize(int n,int c,int r){}public string GetName(){return \"policy\";}public int MoveNext(int[] map,int p,int[] items){"+body+"}}"+helpers;
        async Task<JsonObject> Inspect(string source)
        {var reference=await exchange.Put(new MemoryStream(Encoding.UTF8.GetBytes(source)));return await validation.Validate(scope,reference,exchange.PathFor(reference.SourceKey),default);}
        var observations=new List<JsonObject>();
        try
        {
            var signature=PlayerAnalyzer.Analyze(Code("return -1;").Replace("public int MoveNext","private int MoveNext"),profile:CSharpProfiles.Policy).Inspection;
            Check(signature.EssentialRules=="failed"&&signature.Diagnostics.Any(d=>d.Code=="AR013"&&d.Category=="essential"),"required Player signature is an essential contract error");
            var inheritance=PlayerAnalyzer.Analyze(Code("return -1;").Replace("class Player{","class Player:object{"),profile:CSharpProfiles.Policy).Inspection;
            Check(inheritance.CanPrepare,"object base preserves the Player contract");
            foreach(var (name,source) in new[]{
                ("constructors-properties-helper",Code("var h=new Helper(2);return h.Value;",helpers:"class Helper{public int Value{get;set;} public Helper(int value){Value=value;}}")),
                ("namespaced-entry-with-generic-and-record",Code("var box=new Box<Cell>(new Cell(3));return box.Value.Value;",
                    helpers:"class Box<T>{public Box(T value){Value=value;}public T Value{get;}} record struct Cell(int Value);")
                    .Replace("public class Player", "namespace Arena; public class Player")),
                ("callback-local-recursion",Code("Func<int,int> a=x=>F(x);return a(2)-2;int F(int x){if(x==0)return 0;return 1+F(x-1);}")),
                ("goto-catch-filter-finally",Code("int x=0;again:x++;if(x<2)goto again;try{throw new ArgumentException();}catch(Exception e)when(e is ArgumentException){x=2;}finally{x++;}return x;")),
                ("static-and-instance-state",Code("counter++;cached++;return -1;","static int counter;int cached;")),
                ("tuple-struct-multidimensional",Code("var a=new int[2,2];a[0,0]=2;var p1=(1,2);var d=new Data{X=p1.Item1};return a[0,0]+d.X-1;",helpers:"struct Data{public int X;}"))
            })
            {
                var report=await Inspect(source);Check(report.Bool("ok")&&report.Bool("executionAllowed")&&report["inspection"]!.Text("profile")==CSharpProfiles.Policy,name+" admitted under reset profile");
                Check(PlayerAnalyzer.Analyze(source,profile:CSharpProfiles.Policy).StaticPassed,name+" source analysis aligned");
            }
            foreach(var (name,body) in new[]{("exception","throw new InvalidOperationException();"),("timeout","if(p==0)while(true){}return -1;"),("invalid-result","return 7;"),("allocation-limit","for(int i=0;i<1000;i++){var a=new int[10000];}return -1;")})
            {
                var report=await Inspect(Code(body));observations.Add(report);
                Check(report.Bool("ok")&&report.Bool("executionAllowed")&&report["report"]!.Text("status")=="warning",name+" is a warning after confirmed sample cleanup");
                Check(report["report"]!["sampleFailures"]!.AsArray().Count is >0 and <=4&&JsonSerializer.SerializeToUtf8Bytes(report).Length<65536,name+" retains bounded actionable sample diagnostics");
            }
            var lateInit=Code("throw new InvalidOperationException();").Replace("Initialize(int n,int c,int r){}","Initialize(int n,int c,int r){if(c==40)throw new ArgumentException();}");
            var allocationWarning=await Inspect(Code("for(int i=0;i<10;i++){var a=new int[250000];}return -1;"));
            Check(allocationWarning.Bool("ok")&&allocationWarning.Bool("executionAllowed")&&allocationWarning["inspection"]!["diagnostics"]!.AsArray().Any(d=>d!.Text("code")=="AW004"),"soft allocation observation warns without turning a successful call into a failure");
            var init=await Inspect(lateInit);
            Check(!init.Bool("ok")&&!init.Bool("executionAllowed")&&init["report"]!["diagnostic"]!.Text("phase")=="initialize","warning samples never skip preparation checks on later fixtures");
            foreach(var source in new[]{Code("return System.Environment.TickCount;"),Code("return -1;","public System.Type X;"),"public class Player { nonsense",Code("return -1;").Replace("return \"policy\";","throw new InvalidOperationException();")})
            {var result=await Inspect(source);Check(!result.Bool("ok")&&!result.Bool("executionAllowed"),"essential/unsupported/syntax/preparation failure stays blocked "+checks.Count);}
            var sample=await exchange.Put(new MemoryStream(Encoding.UTF8.GetBytes(Code("for(int i=0;i<30;i++)Debug.Print(\"debug\");throw new InvalidOperationException();"))));
            var js=await exchange.Put(new MemoryStream(Encoding.UTF8.GetBytes("module.exports=class{initialize(){}getName(){return 'healthy'}moveNext(){return -1}}")));
            var map=content.Value["samples"]![0]!["document"]!;var defaults=content.Defaults;defaults["actionMs"]=50;
            var request=new ExecutionRequest{ContractVersion=1,RequestId=Guid.NewGuid(),MatchId=Guid.NewGuid(),Scope=scope,Map=new(){Id=map.Text("id"),Revision=map.Int("revision"),Columns=map.Int("columns"),Rows=map.Int("rows"),Tiles=map["tiles"]!.AsArray().Select(x=>x!.GetValue<int>()).ToArray(),Settings=JsonSerializer.SerializeToElement(defaults)},Options=new(){Mode="practice",BlackMatter=false,DestroyWalls=false},Participants=[new(){PlayerId=0,RunId=Guid.NewGuid(),Language="csharp",Source=sample,StartSlot=0,CharacterId="pengko"},new(){PlayerId=1,RunId=Guid.NewGuid(),Language="javascript",Source=js,StartSlot=1,CharacterId="kobi"}]};
            var game=await execution.Accept(request,default);Check(game.ResetPolicy?.CompilationProfile==CSharpProfiles.Policy&&game.GcLaunch is null,"public opt-in uses reset owner without legacy GC policy");await execution.Start(game);
            using(var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(25)))while(game.Snapshot?["game"]?["players"]?[0]?.Text("executionState")!="disabled")await Task.Delay(10,deadline.Token);
            Check(game.State=="running"&&game.Snapshot!["game"]!["players"]![1]!.Int("turn")>1,"warning-admitted failure disables only its player while JS continues");await execution.Stop(game,"user-stopped");
            Check(execution.View(game).Bool("resultFinalized")&&execution.View(game)["result"]?["recording"]?.Text("status")=="complete","public result appears only after cleanup and recording finalize");
            var journal = await File.ReadAllLinesAsync(Path.Combine(settings.ExecutionRoot, "journals", request.MatchId + ".jsonl"));
            var failedCalls = journal.Select(line => JsonNode.Parse(line)!).Where(e => e.Text("type") == "algorithm-result" && e["payload"]!.Int("player") == 0 && e["payload"]!["result"]!.Text("status") == "exception")
                .Select(e => e["payload"]!["result"]!).ToArray();
            Check(failedCalls.Length > 0 && failedCalls.All(c => c["logs"]!.AsArray().Count is > 0 and <= 30 &&
                c["logs"]!.AsArray().Count + c.Int("droppedLogs") == 31 &&
                c["logs"]!.AsArray().Last()!.GetValue<string>().StartsWith("[실행기]", StringComparison.Ordinal)),
                "full C# user log and the exception diagnostic stay within the runner contract");
            var exceptions = failedCalls.Select(c => c["timings"]!["officialCall"]!).ToArray();
            var totals = game.Result!["officialTiming"]![0]!;
            Check(exceptions.Length > 0 && exceptions.All(c => c.Bool("invoked") && c["elapsedNs"]!.GetValue<long>() >= 0) &&
                totals.Int("invoked") == exceptions.Length && totals.Int("measured") == exceptions.Length &&
                totals["totalNs"]!.GetValue<long>() == exceptions.Sum(c => c["elapsedNs"]!.GetValue<long>()),
                "resettable C# user exceptions keep their official measurements and sum across instances");
            var provisional=new ExecutionRecord{Request=request,Fingerprint="test",State="failed",Result=new JsonObject{["recording"]=new JsonObject{["durableThroughSeq"]=0}}};
            Check(execution.View(provisional)["result"] is null&&!execution.View(provisional).Bool("resultFinalized")&&execution.View(provisional,false)["result"] is not null,"R1 public view hides provisional result without hiding persistent recovery data");
            Check(hosts.ManagedCount==0&&JsonSerializer.SerializeToElement(resources.Status).GetProperty("reservedProcesses").GetInt32()==0,"all policy hosts and reservations released");
        }
        finally{await execution.StopAsync(default);await validation.StopAsync(default);await hosts.StopAsync(default);}
        await File.WriteAllTextAsync(Path.Combine(root,"artifacts/csharp-policy-acceptance.json"),JsonSerializer.Serialize(new{checks,observations,resources=resources.Status},Protocol.JsonOptions));
        Console.WriteLine("C# policy acceptance checks: "+checks.Count+" passed.");
    }
}
