using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Execution.Host.Services;
using CoinHunter.Infrastructure;
using CoinHunter.Infrastructure.Execution;
using CoinHunter.Infrastructure.Resources;
using CoinHunter.Infrastructure.Storage;
using Microsoft.Extensions.Configuration;

internal static class CSharpResetChecks
{
    public static async Task Run(string root)
    {
        var checks=new List<string>();void Assert(bool ok,string label){if(!ok)throw new Exception(label);checks.Add(label);}
        var dir=Path.Combine(root,"artifacts","csharp-reset-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
        var tests=Path.GetDirectoryName(typeof(CSharpResetChecks).Assembly.Location)!;var bin=Directory.GetParent(Directory.GetParent(tests)!.FullName)!.FullName;
        var host=Path.Combine(bin,"CoinHunter.CSharp.Host/debug/CoinHunter.CSharp.Host.dll");
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            ["Backend:RepositoryRoot"]=root,["Backend:DataRoot"]=Path.Combine(dir,"operations"),["Backend:ExchangeRoot"]=Path.Combine(dir,"exchange"),["Backend:ExecutionRoot"]=Path.Combine(dir,"execution"),
            ["Backend:CSharpValidation:Enabled"]="true",["Backend:CSharpValidation:HostAssembly"]=host,["Backend:CSharpResetCandidate:Enabled"]="true"
        }).Build();
        var settings=new StorageSettings(config);var content=new GameContent(settings);var limits=new ExecutionResourceSettings(config);var resources=new ExecutionResources(limits);
        var hosts=new CSharpHostManager(resources);await hosts.StartAsync(default);
        await using var candidate=new CSharpValidationService(settings,content,resources,hosts,config);
        using var execution=new ExecutionManager(settings,content,resources,limits,candidate);
        await execution.StartAsync(default);await candidate.StartAsync(default);
        var exchange=new FileSourceStore(settings.ExchangeRoot);var owner=Guid.NewGuid();
        string Code(string body)=>"using System;public class Player{int turn;public void Initialize(int n,int c,int r){turn=0;}public string GetName(){return \"reset\";}public int MoveNext(int[] map,int p,int[] items){turn++;Debug.Print(\"state=\"+turn+\" p=\"+p);"+body+"}}";
        var cs=await exchange.Put(new MemoryStream(Encoding.UTF8.GetBytes(Code("if(turn==4)throw new InvalidOperationException();return -1;"))));
        var js=await exchange.Put(new MemoryStream(Encoding.UTF8.GetBytes("module.exports=class{initialize(){}getName(){return 'healthy';}moveNext(){return -1;}}")));
        var defaults=content.Defaults;defaults["actionMs"]=50;defaults["runningTimeMs"]=60000;defaults["itemFirstMs"]=60000;
        var cells=new int[36];foreach(int p in new[]{14,15,20,21})cells[p]=500;
        ExecutionRequest Request(SourceReference source,bool opponent=true)=>new(){ContractVersion=1,RequestId=Guid.NewGuid(),MatchId=Guid.NewGuid(),Scope=new(){Kind="user",SubjectId=owner},
            Map=new(){Id="reset-test",Revision=1,Columns=6,Rows=6,Tiles=cells,Settings=JsonSerializer.SerializeToElement(defaults)},Options=new(){Mode="practice",BlackMatter=false,DestroyWalls=false},
            Participants=opponent?[new(){PlayerId=0,RunId=Guid.NewGuid(),Language="csharp",Source=source,StartSlot=0,CharacterId="pengko"},new(){PlayerId=1,RunId=Guid.NewGuid(),Language="javascript",Source=js,StartSlot=1,CharacterId="kobi"}]:[new(){PlayerId=0,RunId=Guid.NewGuid(),Language="csharp",Source=source,StartSlot=0,CharacterId="pengko"}]};
        async Task Until(Func<bool> condition,int seconds=35){using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(seconds));while(!condition())await Task.Delay(10,timeout.Token);}
        async Task<JsonObject[]> Journal(ExecutionRecord record)
        {
            var path=Path.Combine(settings.ExecutionRoot,"journals",record.Request.MatchId+".jsonl");
            return (await File.ReadAllLinesAsync(path)).Select(line=>JsonNode.Parse(line)!.AsObject()).ToArray();
        }
        var rows=new List<object>();
        try
        {
            var readiness=JsonSerializer.SerializeToElement(candidate.Readiness);
            Assert(readiness.GetProperty("resetCandidate").GetProperty("enabled").GetBoolean()&&!readiness.GetProperty("resetCandidate").GetProperty("publicEnabled").GetBoolean(),"readiness separates private reset availability from public capability");
            var admission=CSharpResetPolicy.Read(config)!.ForGame(2,2);
            Assert(admission.Engine.ProcessCount==(OperatingSystem.IsWindows()?3:384),"reset admission includes JavaScript child processes in the engine scope");
            try{CSharpResetPolicy.Read(config)!.ForGame(4,0);throw new Exception("Underfunded reset game admitted.");}catch(ServiceFault e)when(e.Status==429){checks.Add("aggregate C# member budgets reject an underfunded game before execution");}
            try{await execution.Accept(Request(cs),default);throw new Exception("Private reset option enabled public gameplay.");}catch(ServiceFault e)when(e.Status==503){checks.Add("reset configuration cannot activate public C# beta");}
            var game=await execution.Accept(Request(cs),default,true);
            Assert(game.CSharpPlayers[0] is CSharpResetPlayer&&game.ResetPolicy is not null&&game.GcLaunch is null,"private reset actor selected without experimental GC mixing");
            var initial=game.CSharpPlayers[0].RuntimeIdentity!;var descriptor=game.CSharpPlayers[0].Descriptor.DeepClone();
            var privateSource=Path.Combine(settings.ExecutionRoot,"games",game.Request.MatchId.ToString(),"sources",cs.SourceKey+".js");File.Delete(privateSource);
            var artifactRoot=Path.Combine(settings.ExecutionRoot,"csharp","reset-candidate","artifacts","objects",owner.ToString("N"));
            var dll=Directory.GetFiles(artifactRoot,"artifact.dll",SearchOption.AllDirectories).Single();var time=File.GetLastWriteTimeUtc(dll);var hash=CSharpArtifactKeys.Hash(await File.ReadAllBytesAsync(dll));
            await execution.Start(game);
            await Until(()=>game.Snapshot?["game"]?["players"]?[0]?.Text("executionState")=="disabled"||game.State is "closed" or "failed");
            Assert(game.State!="failed"&&game.Snapshot?["game"]?["players"]?[0]?.Text("executionState")=="disabled","repeated failures disable only the affected player");
            int otherTurn=game.Snapshot!["game"]!["players"]![1]!.Int("turn");
            await Until(()=>game.Snapshot?["game"]?["players"]?[1]?.Int("turn")>otherTurn+2);
            Assert(game.Snapshot!["game"]!["players"]![0]!.Int("position")==0,"reset preserves engine-owned position");
            await execution.Stop(game,"user-stopped");var log=await Journal(game);
            var events=log.Where(e=>e.Text("type")=="runner-lifecycle").Select(e=>e["payload"]!).ToArray();
            Assert(events.Count(e=>e.Text("state")=="ready")==3&&events.Last().Text("reason")=="reset-limit","bounded total reset count stops a repeated fourth-call failure");
            var identities=events.Where(e=>e.Text("state")=="ready").Select(e=>e.Text("instanceId")).Prepend(initial.InstanceId.ToString()).ToArray();
            Assert(identities.Distinct().Count()==4,"each reset creates a distinct persistent instance");
            var results=log.Where(e=>e.Text("type")=="algorithm-result"&&e["payload"]!.Int("player")==0).Select(e=>e["payload"]!).ToArray();
            Assert(results.Count(e=>e["result"]!.Text("status")=="exception")==4&&results.Select(e=>e["result"]!.Int("callId")).SequenceEqual(Enumerable.Range(1,16)),"each failed logical call settles once and call IDs survive reset");
            Assert(game.Result?["recording"]?.Text("status")=="complete"&&hash==CSharpArtifactKeys.Hash(await File.ReadAllBytesAsync(dll))&&File.GetLastWriteTimeUtc(dll)==time&&!File.Exists(privateSource),"reset reuses pinned DLL without recompiling or rereading original source");
            var recorded=JsonSerializer.Serialize(log);
            Assert(!recorded.Contains(descriptor.Text("token"))&&!recorded.Contains(descriptor.Text("turnToken"))&&!recorded.Contains("Debug.Print"),"game journal never contains channel credentials or source code");
            Assert(hosts.ManagedCount==0,"reset game closes every host generation");rows.Add(new{kind="repeated-user-exception",result=game.Result,transitions=events});

            var slow=await exchange.Put(new MemoryStream(Encoding.UTF8.GetBytes(Code("if(turn==4)while(true){}return -1;"))));
            var timeoutGame=await execution.Accept(Request(slow),default,true);var original=timeoutGame.CSharpPlayers[0].RuntimeIdentity!;
            await execution.Start(timeoutGame);await Until(()=>timeoutGame.Snapshot?["game"]?["players"]?[0]?.Int("turn")>=6);
            Assert(timeoutGame.CSharpPlayers[0].RuntimeIdentity?.InstanceId==original.InstanceId,"settled timeout preserves same host and instance");
            await execution.Stop(timeoutGame,"user-stopped");var timeoutLog=await Journal(timeoutGame);
            Assert(timeoutLog.Any(e=>e.Text("type")=="algorithm-result"&&e["payload"]!["result"]!.Text("status")=="timeout")&&!timeoutLog.Any(e=>e.Text("type")=="runner-lifecycle"),"normal timeout does not consume reset allowance");

            var crash=await execution.Accept(Request(slow),default,true);await execution.Start(crash);
            await Until(()=>crash.Snapshot?["game"]?["players"]?[0]?.Int("turn")==4&&crash.Snapshot?["game"]?["players"]?[0]?.Bool("thinking")==true);
            var dead=crash.CSharpPlayers[0].RuntimeIdentity!;using(var process=Process.GetProcessById(dead.ProcessId))process.Kill(false);
            await Until(()=>crash.CSharpPlayers[0].RuntimeIdentity?.InstanceId!=dead.InstanceId&&crash.Snapshot?["game"]?["players"]?[0]?.Text("executionState")=="ready");
            await execution.Stop(crash,"user-stopped");var crashLog=await Journal(crash);
            Assert(crashLog.Any(e=>e.Text("type")=="algorithm-unavailable"&&e["payload"]!.Text("classification")=="infrastructure")&&!crashLog.Any(e=>e.Text("type")=="algorithm-result"&&e["payload"]!.Int("player")==0&&e["payload"]!["result"]!.Text("status")=="exception"),"externally killed host recovers without fabricated user exception penalty");

            var cancelling=await execution.Accept(Request(cs),default,true);await execution.Start(cancelling);
            await Until(()=>cancelling.Snapshot?["game"]?["players"]?[0]?.Text("executionState")=="resetting");
            await execution.Stop(cancelling,"user-stopped");var cancelledLog=await Journal(cancelling);
            var finish=cancelledLog.Single(e=>e.Text("type")=="finished").Int("seq");
            Assert(!cancelledLog.Any(e=>e.Int("seq")>finish&&e.Text("type")=="runner-lifecycle")&&hosts.ManagedCount==0,"game stop during reset drains new hosts and rejects late readiness");

            config["Backend:CSharpResetCandidate:MaxResets"]="10";config["Backend:CSharpResetCandidate:MaxWindowResets"]="1";
            var window=await execution.Accept(Request(cs),default,true);await execution.Start(window);
            await Until(()=>window.Snapshot?["game"]?["players"]?[0]?.Text("executionState")=="disabled");await execution.Stop(window,"user-stopped");
            Assert((await Journal(window)).Any(e=>e.Text("type")=="runner-lifecycle"&&e["payload"]!.Text("reason")=="reset-window-limit"),"rolling window bounds reset bursts independently of total limit");
            config["Backend:CSharpResetCandidate:MaxWindowResets"]="3";
            var repeated=await exchange.Put(new MemoryStream(Encoding.UTF8.GetBytes(Code("if(map.Length==36&&map[15]==500)throw new InvalidOperationException();return -1;"))));
            var consecutive=await execution.Accept(Request(repeated),default,true);await execution.Start(consecutive);
            await Until(()=>consecutive.Snapshot?["game"]?["players"]?[0]?.Text("executionState")=="disabled");await execution.Stop(consecutive,"user-stopped");
            Assert((await Journal(consecutive)).Any(e=>e.Text("type")=="runner-lifecycle"&&e["payload"]!.Text("reason")=="consecutive-failure-limit"),"consecutive failures disable an algorithm before reset storm");
            var allocation=await exchange.Put(new MemoryStream(Encoding.UTF8.GetBytes(Code("if(turn==4){for(int i=0;i<1000;i++){var a=new int[10000];}}return -1;"))));
            var memory=await execution.Accept(Request(allocation),default,true);await execution.Start(memory);
            await Until(()=>memory.Snapshot?["game"]?["players"]?[0]?.Text("executionState")=="ready");await execution.Stop(memory,"user-stopped");
            Assert((await Journal(memory)).Any(e=>e.Text("type")=="runner-lifecycle"&&e["payload"]!.Text("reason")=="call-allocation-bytes"),"hard allocation failure is recovered with a fresh process");

            config["Backend:CSharpResetCandidate:MaxResets"]="1";
            var alone=await execution.Accept(Request(cs,false),default,true);await execution.Start(alone);await alone.Closed.Task.WaitAsync(TimeSpan.FromSeconds(35));
            Assert(alone.Result?.Text("reason")=="all-players-disabled"&&alone.Result?["recording"]?.Text("status")=="complete","all disabled players end the game with a durable reason");
            foreach(var scenario in new[]{"watchdog","reinitialization","preparation"})
            {
                var policy=CSharpResetPolicy.Read(config)! with{FirstHostProbe=scenario=="watchdog"?-1:0};
                var code=Code(scenario=="watchdog"?"return -1;":"throw new InvalidOperationException();");
                var path=Path.Combine(dir,scenario+".cs");await File.WriteAllTextAsync(path,code);var hashCode=CSharpArtifactKeys.Hash(Encoding.UTF8.GetBytes(code));
                await using var store=new CSharpPreparationStore(Path.Combine(dir,scenario+"-cache"),host,resources,new(policy.Member,TimeSpan.FromSeconds(30),16*1024*1024,1024*1024,64*1024*1024){CompilationProfile=CSharpProfiles.Foundations});
                var prepared=await store.PrepareAsync(owner,path,hashCode);
                using var rootScope=resources.Reserve(policy.Game);
                var driverSource=await exchange.Put(new MemoryStream(Encoding.UTF8.GetBytes(code)));var driverGame=Request(driverSource,false);var participant=driverGame.Participants[0];
                var launch=new CSharpPreparedLaunch(host,owner,prepared.Key!,0,6,6,policy.Member,new(TimeSpan.FromMilliseconds(scenario=="watchdog"?15000:1000),TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(2),TimeSpan.FromMilliseconds(100),TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(5)))
                    {ParentResources=rootScope,CompilationProfile=CSharpProfiles.Foundations,ResetCandidate=true,ProbeStall=scenario=="watchdog"?0:scenario=="preparation"?-5:-6};
                var pinned=await store.AcquireAsync(owner,prepared.Key!);var actor=new CSharpResetPlayer(driverGame,participant,pinned,store,hosts,launch,policy);
                using var node=new Process{StartInfo=new ProcessStartInfo("node"){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true}};
                node.StartInfo.ArgumentList.Add(Path.Combine(root,"backend/tests/node/csharp-reset-client.js"));CSharpHostSession.RestrictEnvironment(node.StartInfo);
                node.Start();rootScope.Assign(node);var output=node.StandardOutput.ReadToEndAsync();var errors=node.StandardError.ReadToEndAsync();
                try
                {
                    await node.StandardInput.WriteLineAsync(new JsonObject{["descriptor"]=actor.Descriptor.DeepClone(),["scenario"]=scenario}.ToJsonString());node.StandardInput.Close();
                    await node.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));var text=await output;
                    Assert(node.ExitCode==0,"actual host "+scenario+" reset driver: "+await errors);rows.Add(JsonSerializer.Deserialize<JsonElement>(text));
                }
                finally{await actor.Close();await rootScope.TerminateAndDrain().WaitAsync(TimeSpan.FromSeconds(5));await node.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));}
                Assert(await store.EvictAsync(owner,prepared.Key!),"game-lifetime artifact lease releases after "+scenario+" closure");
            }
            var ledger=JsonSerializer.SerializeToElement(resources.Status);
            Assert(hosts.ManagedCount==0&&ledger.GetProperty("reservedProcesses").GetInt32()==0&&ledger.GetProperty("reservedMemoryBytes").GetInt64()==0,"all generations and root resource reservations drain");
        }
        finally{await execution.StopAsync(default);await candidate.StopAsync(default);await hosts.StopAsync(default);}
        await File.WriteAllTextAsync(Path.Combine(root,"artifacts/csharp-reset-checks.json"),JsonSerializer.Serialize(new{checks,rows,resources=resources.Status,hosts=hosts.Status}));
        Console.WriteLine("C# reset checks: "+checks.Count+" passed.");
    }
}
