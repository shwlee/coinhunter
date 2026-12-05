using System.Diagnostics;
using System.Runtime;
using System.Text.Json;

// Trusted probe fixtures only. ControlledExecution is obsolete and explicitly unsafe
// for production. The parent reaps a failing experiment, never a game-turn timeout.
var mode = args.FirstOrDefault() ?? "controlled";
var player = new Player();
player.Initialize(0, int.Parse(args.ElementAtOrDefault(1) ?? "20"), int.Parse(args.ElementAtOrDefault(2) ?? "16"));
var instanceId = Guid.NewGuid();
var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
Console.WriteLine(JsonSerializer.Serialize(new { ready = true, name = player.GetName(), pid = Environment.ProcessId, instanceId, runtime = Environment.Version.ToString(), mode }, options));
string? line;
while ((line = Console.ReadLine()) is not null)
{
    var request = JsonSerializer.Deserialize<Request>(line, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    var started = Stopwatch.GetTimestamp();
    var status = "ok"; var direction = -1;
    if (request.Operation == "close") break;
    if (request.Operation == "inspect")
    {
        Console.WriteLine(JsonSerializer.Serialize(new { request.CallId, status = "inspection", active = Volatile.Read(ref player.Active), heartbeat = Volatile.Read(ref player.Heartbeat), pid = Environment.ProcessId, instanceId }, options));
        continue;
    }
    try
    {
        using var cancellation = new CancellationTokenSource();
        if (mode == "controlled")
        {
            // Arm only for actual user-call entry, not source loading/JIT preparation.
            using var timer = new Timer(_ => { try { cancellation.Cancel(); } catch (ObjectDisposedException) { } }, null, 500, Timeout.Infinite);
            ControlledExecution.Run(() => direction = player.MoveNext(request), cancellation.Token);
        }
        else
        {
            var work = Task.Run(() => player.MoveNext(request), cancellation.Token);
            if (await Task.WhenAny(work, Task.Delay(500)) != work)
            {
                cancellation.Cancel(); status = "wait-expired-still-running";
            }
            else direction = await work;
        }
    }
    catch (OperationCanceledException) { status = "timeout"; }
    catch (Exception error) { status = "exception:" + error.GetType().Name; }
    Console.WriteLine(JsonSerializer.Serialize(new { request.CallId, status, direction,
        elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds, pid = Environment.ProcessId, instanceId,
        calls = player.Calls, player.Saved, player.Constructions, player.Initializations, player.NameCalls,
        active = Volatile.Read(ref player.Active), heartbeat = Volatile.Read(ref player.Heartbeat), player.AllocationBytes }, options));
}

sealed record Request(int CallId, string Operation, int[] Map, int Position, int[] Items);
sealed class Player
{
    public int Calls, Saved, Active, Constructions = 1, Initializations, NameCalls;
    public long Heartbeat, AllocationBytes;
    private int columns;
    private byte[]? memory;
    public void Initialize(int number, int column, int row) { columns = column; Initializations++; }
    public string GetName() { NameCalls++; return "stage4-dotnet"; }
    public int MoveNext(Request request)
    {
        Interlocked.Increment(ref Active); Calls++;
        try
        {
            switch (request.Operation)
            {
                case "loop": Saved = 3; while (true) Interlocked.Increment(ref Heartbeat);
                case "catch-loop":
                    Saved = 3;
                    try { while (true) Interlocked.Increment(ref Heartbeat); }
                    catch { while (true) Interlocked.Increment(ref Heartbeat); }
                case "finally-loop":
                    Saved = 3;
                    try { while (true) Interlocked.Increment(ref Heartbeat); }
                    finally { while (true) Interlocked.Increment(ref Heartbeat); }
                case "native": Thread.Sleep(2000); return 2;
                case "recurse": return Recurse(0);
                case "allocate":
                    memory = new byte[40 * 1024 * 1024];
                    for (var i = 0; i < memory.Length; i += 4096) memory[i] = 1;
                    AllocationBytes = memory.Length; return 2;
                case "file": return File.ReadAllText("artifacts/runner-stage4/probe-sentinel.txt") == "synthetic-stage4" ? 1 : 0;
                case "thread":
                    var ran = false; var thread = new Thread(() => ran = true) { IsBackground = true };
                    thread.Start(); thread.Join(); return ran ? 1 : 0;
                case "socket": using (var socket = new System.Net.Sockets.Socket(System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp)) return 1;
                case "read":
                    var sum = request.Position;
                    foreach (var tile in request.Map) sum += tile;
                    foreach (var item in request.Items) sum += item;
                    Saved = sum; return sum & 3;
                default: return Saved == 3 ? 3 : 2;
            }
        }
        finally { Interlocked.Decrement(ref Active); }
    }
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)]
    private int Recurse(int n) => n == int.MaxValue ? columns : 1 + Recurse(n + 1);
}
