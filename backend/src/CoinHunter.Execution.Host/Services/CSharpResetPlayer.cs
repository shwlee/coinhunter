using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Execution;

namespace CoinHunter.Execution.Host.Services;

// Game-lifetime owner. Its immutable artifact lease outlives every host generation.
internal sealed class CSharpResetPlayer:ICSharpGamePlayer
{
    private sealed record Command(int Version,Guid Id,string Method,Guid GameId,int PlayerId,Guid RunId,Guid ArtifactId,string Token,JsonElement Input);
    private readonly ExecutionRequest game;
    private readonly ParticipantRequest player;
    private readonly CSharpArtifactLease lease;
    private readonly CSharpPreparationStore store;
    private readonly CSharpHostManager manager;
    private readonly CSharpPreparedLaunch launch;
    private readonly CSharpResetPolicy policy;
    private readonly Guid artifactId=Guid.NewGuid();
    private readonly string secret=Secret();
    private readonly NamedPipeServerStream pipe;
    private readonly CancellationTokenSource stopping=new();
    private readonly SemaphoreSlim writes=new(1);
    private readonly Task serving;
    private readonly Queue<long> resetTimes=new();
    private readonly JsonObject artifact;
    private CSharpHostSession? session;
    private string turns=NewPipe(),turnToken=Secret();
    private int busy,epoch,resets,consecutiveFailures;
    private bool initialized,released,cleanupUnknown,disabled;
    private JsonObject? failure;
    public JsonObject Descriptor {get;}
    public CSharpHostReady? RuntimeIdentity=>session?.Identity;
    private static string Secret()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    private static string NewPipe()=>"coinhunter-reset-"+Guid.NewGuid().ToString("N");
    private static string Endpoint(string name)=>OperatingSystem.IsWindows()?@"\\.\pipe\"+name:Path.Combine(Path.GetTempPath(),"CoreFxPipe_"+name);
    public CSharpResetPlayer(ExecutionRequest game,ParticipantRequest player,CSharpArtifactLease lease,CSharpPreparationStore store,CSharpHostManager manager,CSharpPreparedLaunch launch,CSharpResetPolicy policy)
    {
        this.game=game;this.player=player;this.lease=lease;this.store=store;this.manager=manager;this.launch=launch;this.policy=policy;
        if(!CSharpProfiles.Resettable(launch.CompilationProfile)||launch.ExperimentalGcWindow||!launch.ResetCandidate)throw new ArgumentException("Reset launch required.");
        if(game.Scope.Kind!="user"||launch.Owner!=game.Scope.SubjectId||lease.Manifest.Owner!=launch.Owner||lease.Manifest.Key!=launch.Key||lease.Manifest.SourceHash!=player.Source.Sha256||launch.PlayerNumber!=player.PlayerId||launch.Columns!=game.Map.Columns||launch.Rows!=game.Map.Rows)
            throw new InvalidDataException("Reset artifact/source/game binding mismatch.");
        var name=NewPipe();pipe=new(name,PipeDirection.InOut,1,PipeTransmissionMode.Byte,PipeOptions.Asynchronous|PipeOptions.CurrentUserOnly);
        var manifest=lease.Manifest;
        artifact=new JsonObject{
            ["contractVersion"]=1,["artifactId"]=artifactId.ToString(),["language"]="csharp",["source"]=JsonSerializer.SerializeToNode(player.Source,Protocol.JsonOptions),
            ["content"]=new JsonObject{["artifactKey"]=artifactId.ToString(),["sha256"]=manifest.DllHash,["byteLength"]=manifest.DllBytes},["format"]="dotnet-assembly",["profileId"]=manifest.Toolchain.Profile,
            ["toolchain"]=new JsonObject{["name"]="roslyn",["version"]=manifest.Toolchain.Key},["runtime"]=new JsonObject{["name"]="dotnet-csharp-policy",["version"]=manifest.Toolchain.Runtime},
            ["adapterVersion"]="csharp-reset-pipe-v3",["target"]=new JsonObject{["os"]=OperatingSystem.IsWindows()?"win32":"linux",["architecture"]=System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()},["optionsHash"]=manifest.Toolchain.Key};
        Descriptor=new JsonObject{["gameId"]=game.MatchId.ToString(),["playerId"]=player.PlayerId,["runId"]=player.RunId.ToString(),["artifact"]=artifact.DeepClone(),["buildKey"]=manifest.Key,
            ["endpoint"]=Endpoint(name),["token"]=secret,["turnEndpoint"]=Endpoint(turns),["turnToken"]=turnToken,["reset"]=new JsonObject{["version"]=1,["maxResets"]=policy.MaxResets,["preparationMs"]=policy.PreparationMs}};
        serving=Serve();
    }
    private JsonObject Info()
    {
        var identity=session?.Identity??throw new InvalidOperationException("Host is not ready.");
        return new(){["contractVersion"]=1,["gameId"]=game.MatchId.ToString(),["playerId"]=player.PlayerId,["runId"]=player.RunId.ToString(),["instanceId"]=identity.InstanceId.ToString(),["hostId"]=identity.Generation.ToString(),
            ["language"]="csharp",["name"]=session!.Name,["runtime"]=artifact["runtime"]!.DeepClone(),["adapterVersion"]="csharp-reset-pipe-v3"};
    }
    private async Task StartHost(long firstCall)
    {
        stopping.Token.ThrowIfCancellationRequested();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);timeout.CancelAfter(policy.PreparationMs);
        session=await manager.CreatePreparedAsync(store,launch with{GameChannel=new(turns,turnToken,game.MatchId,player.PlayerId,player.RunId,artifactId){FirstCallId=firstCall},ProbeStall=epoch==0?policy.FirstHostProbe:launch.ProbeStall},timeout.Token);
        stopping.Token.ThrowIfCancellationRequested();
    }
    private void Bind(JsonElement input)
    {
        if(session?.Identity is not { } identity||input.GetProperty("epoch").GetInt32()!=epoch||input.GetProperty("hostId").GetGuid()!=identity.Generation||input.GetProperty("instanceId").GetGuid()!=identity.InstanceId)
            throw new InvalidDataException("Stale reset generation.");
    }
    private async Task<JsonObject> Failure(JsonElement input)
    {
        Bind(input);long call=input.GetProperty("callId").GetInt64();if(call<1)throw new InvalidDataException("Invalid logical failure call.");
        if(failure is not null)
        {if(failure["callId"]!.GetValue<long>()!=call)throw new InvalidDataException("Another failure is already settled.");return failure.DeepClone().AsObject();}
        var current=session!;var wait=Stopwatch.StartNew();CSharpSessionProgress progress;
        while(true)
        {
            stopping.Token.ThrowIfCancellationRequested();progress=current.Progress;
            if(call<progress.LastLogicalCallId||call>progress.LastLogicalCallId+1)throw new InvalidDataException("Failure call sequence mismatch.");
            if(progress.LastCall is {Status:"exception" or "operation-limit" or "cancelled"} prior&&prior.LogicalCallId!=call)throw new InvalidDataException("A failed call cannot be skipped.");
            bool typed=progress.LastCall is {Status:"exception" or "operation-limit" or "cancelled"} outcome&&outcome.LogicalCallId==call;
            if(typed||current.Termination.IsCompleted)break;
            // A flushed good reply can be lost with its pipe. Only an observed
            // termination authorizes recovery; a client request cannot turn a
            // healthy host into a resettable failure.
            if(wait.Elapsed>TimeSpan.FromSeconds(12))throw new IOException("No authoritative host failure.");
            await Task.Delay(5,stopping.Token);
        }
        var judged=progress.LastCall?.LogicalCallId==call?progress.LastCall:null;
        bool user=judged?.Status is "exception" or "operation-limit";
        var close=await current.StopAsync(user?"candidate-failed":"host-transport-failed");
        stopping.Token.ThrowIfCancellationRequested();
        progress=current.Progress;
        // A direct reply may arrive before the independent observer consumes
        // the settlement. Recheck the same logical call after confirmed close.
        if (progress.LastCall?.LogicalCallId == call)
        {
            judged = progress.LastCall;
            user = judged.Status is "exception" or "operation-limit";
        }
        if(progress.SuccessfulCalls>0)consecutiveFailures=0;
        if(user)consecutiveFailures++;
        long now=Stopwatch.GetTimestamp();while(resetTimes.TryPeek(out var tick)&&Stopwatch.GetElapsedTime(tick,now).TotalMilliseconds>=policy.WindowMs)resetTimes.Dequeue();
        string? blocked=null;
        if(!close.CleanupConfirmed){cleanupUnknown=true;blocked="cleanup-unconfirmed";}
        else if(close.Reason is not ("candidate-failed" or "host-transport-failed" or "host-failed" or "data-disconnected" or "process-exited" or "unexpected-host-close" or "execution-unsettled" or "start-notification-missing" or "control-unresponsive" or "stop-unsettled"))blocked=close.Reason;
        else if(resets>=policy.MaxResets)blocked="reset-limit";
        else if(consecutiveFailures>=policy.MaxConsecutiveFailures)blocked="consecutive-failure-limit";
        else if(resetTimes.Count>=policy.MaxWindowResets)blocked="reset-window-limit";
        disabled=blocked is not null;
        failure=new JsonObject{["version"]=1,["ticket"]=Guid.NewGuid().ToString(),["epoch"]=epoch,["gameId"]=game.MatchId.ToString(),["playerId"]=player.PlayerId,["runId"]=player.RunId.ToString(),["artifactId"]=artifactId.ToString(),
            ["hostId"]=current.Identity!.Generation.ToString(),["instanceId"]=current.Identity.InstanceId.ToString(),["callId"]=call,["classification"]=user?"user":"infrastructure",["status"]=user?judged!.Status:null,
            ["reason"]=user?judged!.LimitCode??judged.Runtime?.ErrorType??"user-exception":close.Reason,["executionMs"]=judged?.ElapsedMs,["officialCall"]=JsonSerializer.SerializeToNode(judged?.OfficialCall,Protocol.JsonOptions),["callStarted"]=progress.LastLogicalCallId==call&&(progress.CallStarted||judged is not null),
            ["executionSettled"]=close.CleanupConfirmed,["cleanupConfirmed"]=close.CleanupConfirmed,["canReset"]=!disabled,["disabledReason"]=blocked,["resets"]=resets,["consecutiveFailures"]=consecutiveFailures,
            ["runtime"]=JsonSerializer.SerializeToNode(judged?.Runtime,Protocol.JsonOptions)};
        return failure.DeepClone().AsObject();
    }
    private async Task<JsonObject> Reset(JsonElement input)
    {
        Bind(input);
        if(failure is null||disabled||input.GetProperty("ticket").GetGuid()!=Guid.Parse(failure["ticket"]!.GetValue<string>())||input.GetProperty("afterCallId").GetInt64()!=failure["callId"]!.GetValue<long>()||session!.Closure?.CleanupConfirmed!=true)
            throw new InvalidDataException("Unapproved reset request.");
        var previous=session.Identity!;var ticket=failure["ticket"]!.GetValue<string>();long after=failure["callId"]!.GetValue<long>();
        resets++;resetTimes.Enqueue(Stopwatch.GetTimestamp());epoch++;turns=NewPipe();turnToken=Secret();
        var started=Stopwatch.GetTimestamp();
        try
        {
            await StartHost(after+1);
            failure=null;
            return new(){["version"]=1,["state"]="ready",["ticket"]=ticket,["epoch"]=epoch,["afterCallId"]=after,["previousHostId"]=previous.Generation.ToString(),["previousInstanceId"]=previous.InstanceId.ToString(),["info"]=Info(),["turnEndpoint"]=Endpoint(turns),["turnToken"]=turnToken,["resets"]=resets,["preparationMs"]=Stopwatch.GetElapsedTime(started).TotalMilliseconds};
        }
        catch(OperationCanceledException)when(stopping.IsCancellationRequested){throw;}
        catch(CSharpHostFailure error)when(!error.CleanupConfirmed)
        {cleanupUnknown=true;disabled=true;return new(){["version"]=1,["state"]="disabled",["ticket"]=ticket,["epoch"]=epoch,["afterCallId"]=after,["reason"]="cleanup-unconfirmed",["runtime"]=JsonSerializer.SerializeToNode(error.Fault?.Runtime,Protocol.JsonOptions)};}
        catch(Exception error)when(error is IOException or InvalidOperationException or OperationCanceledException or CoinHunter.Infrastructure.Storage.ServiceFault)
        {var fault=(error as CSharpHostFailure)?.Fault;disabled=true;return new(){["version"]=1,["state"]="disabled",["ticket"]=ticket,["epoch"]=epoch,["afterCallId"]=after,["reason"]=fault is null?"reset-infrastructure-unavailable":"reinitialization-failed",["phase"]=fault?.Phase,["status"]=fault?.Status,["runtime"]=JsonSerializer.SerializeToNode(fault?.Runtime,Protocol.JsonOptions)};}
    }
    private async Task Serve()
    {
        var queue=Channel.CreateBounded<Command>(1);var ids=new HashSet<Guid>();Task worker=Task.CompletedTask;Command? close=null;
        try
        {
            await pipe.WaitForConnectionAsync(stopping.Token);
            worker=Task.Run(async()=>
            {
                try
                {
                    await foreach(var command in queue.Reader.ReadAllAsync(stopping.Token))
                    {
                        JsonObject result;
                        if(command.Method=="initialize")
                        {
                            if(initialized||command.Input.GetProperty("playerNumber").GetInt32()!=player.PlayerId||command.Input.GetProperty("columns").GetInt32()!=game.Map.Columns||command.Input.GetProperty("rows").GetInt32()!=game.Map.Rows)throw new InvalidDataException("Initialization binding mismatch.");
                            initialized=true;
                            try { await StartHost(1); }
                            catch (CSharpHostFailure error) when (!error.CleanupConfirmed) { cleanupUnknown=true; throw; }
                            catch (CSharpHostFailure error) when (error.CleanupConfirmed &&
                                error.Fault is { Status: "exception" or "timeout" or "invalid-result" or "operation-limit" } fault)
                            {
                                disabled=true;
                                Interlocked.Exchange(ref busy,0);
                                await Send(new { version=1, id=command.Id, ok=false,
                                    error=new { status="exception", initializationFailure=$"{fault.Phase}:{fault.Status}" } });
                                continue;
                            }
                            result=new(){["info"]=Info(),["epoch"]=epoch,["turnEndpoint"]=Endpoint(turns),["turnToken"]=turnToken};
                        }
                        else if(command.Method=="failure"&&initialized)result=await Failure(command.Input);
                        else if(command.Method=="reset"&&initialized)result=await Reset(command.Input);
                        else throw new InvalidDataException("Unknown reset lifecycle command.");
                        Interlocked.Exchange(ref busy,0);await Send(new{version=1,id=command.Id,ok=true,result});
                    }
                }
                catch{stopping.Cancel();throw;}
            });
            while(!stopping.IsCancellationRequested)
            {
                var bytes=await Read(stopping.Token);if(bytes is null)break;
                var command=JsonSerializer.Deserialize<Command>(bytes,Protocol.JsonOptions)??throw new InvalidDataException("Missing command.");
                if(command.Version!=1||command.Id==Guid.Empty||ids.Count>=256||!ids.Add(command.Id)||command.GameId!=game.MatchId||command.PlayerId!=player.PlayerId||command.RunId!=player.RunId||command.ArtifactId!=artifactId||command.Token is null||command.Token.Length!=secret.Length||!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(command.Token),Encoding.UTF8.GetBytes(secret)))throw new InvalidDataException("Reset channel binding mismatch.");
                if(command.Method=="close"){close=command;break;}
                if(command.Method is not("initialize" or "failure" or "reset")||Interlocked.CompareExchange(ref busy,1,0)!=0||!queue.Writer.TryWrite(command))throw new InvalidDataException("Concurrent lifecycle command.");
            }
        }
        catch(OperationCanceledException)when(stopping.IsCancellationRequested){}
        catch(IOException){}
        finally
        {
            stopping.Cancel();queue.Writer.TryComplete();try{await worker;}catch{}
            bool confirmed=!cleanupUnknown&&(session is null||(await session.StopAsync("game-channel-closed")).CleanupConfirmed);
            if(confirmed)
            {
                if(close is not null)try{await Send(new{version=1,id=close.Id,ok=true,result=new{contractVersion=1,runId=player.RunId,resourcesReleased=true}});}catch{}
                lease.Dispose();released=true;
            }
            pipe.Dispose();
        }
        if(!released)throw new IOException("Reset player cleanup unconfirmed; game artifact lease retained.");
    }
    private async Task<byte[]?> Read(CancellationToken token)
    {
        var header=new byte[4];if(await pipe.ReadAsync(header.AsMemory(0,1),token)==0)return null;
        await pipe.ReadExactlyAsync(header.AsMemory(1),token);int count=BinaryPrimitives.ReadInt32LittleEndian(header);if(count is <1 or >65536)throw new InvalidDataException("Lifecycle frame limit.");
        var bytes=new byte[count];await pipe.ReadExactlyAsync(bytes,token);return bytes;
    }
    private async Task Send(object value)
    {
        using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(2));await writes.WaitAsync(timeout.Token);
        try{var bytes=JsonSerializer.SerializeToUtf8Bytes(value,Protocol.JsonOptions);if(bytes.Length>65536)throw new IOException("Lifecycle response limit.");var header=new byte[4];BinaryPrimitives.WriteInt32LittleEndian(header,bytes.Length);await pipe.WriteAsync(header,timeout.Token);await pipe.WriteAsync(bytes,timeout.Token);await pipe.FlushAsync(timeout.Token);}finally{writes.Release();}
    }
    public async Task Close()
    {stopping.Cancel();try{await serving;}catch when(released){}if(!released)throw new IOException("Reset player resources retained.");}
}
