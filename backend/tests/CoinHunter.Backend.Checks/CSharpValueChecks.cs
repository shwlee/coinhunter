using System.Diagnostics;
using System.Text.Json;
using CoinHunter.CSharp.Analysis;
using CoinHunter.Infrastructure.Resources;
using Microsoft.Extensions.Configuration;

internal static class CSharpValueChecks
{
    public static async Task Run(string root)
    {
        var resources = new ExecutionResources(new ExecutionResourceSettings(new ConfigurationBuilder().Build()));
        using var group = resources.Reserve(new ResourceProfile("csharp-values-checks", 1536L*1024*1024, OperatingSystem.IsWindows()?2:128, 10000));
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute=false, CreateNoWindow=true, RedirectStandardInput=true, RedirectStandardOutput=true, RedirectStandardError=true };
        CSharpHostChecks.RestrictEnvironment(info);
        if(Path.GetFileNameWithoutExtension(Environment.ProcessPath)=="dotnet") info.ArgumentList.Add(typeof(CSharpValueChecks).Assembly.Location);
        info.ArgumentList.Add(root); info.ArgumentList.Add("csharp-values-child");
        using var process = new Process { StartInfo=info }; process.Start();
        try
        {
            group.Assign(process); var output=process.StandardOutput.ReadToEndAsync(); var errors=process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync("go"); process.StandardInput.Close();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120));
            if(process.ExitCode!=0) throw new Exception(await errors);
            var report=await output;
            await File.WriteAllTextAsync(Path.Combine(root,"artifacts/csharp-values-checks.json"),report);
            Console.WriteLine("C# data shapes: "+JsonDocument.Parse(report).RootElement.GetProperty("checks").GetArrayLength()+" passed in isolated OS-limited process.");
        }
        finally { using var limit=new CancellationTokenSource(TimeSpan.FromSeconds(10)); await group.TerminateAndDrain(limit.Token); }
    }
    public static void Child(string root)
    {
        if(Console.ReadLine()!="go") throw new Exception("Resource gate closed.");
        var checks=new List<string>();
        using(var profile=JsonDocument.Parse(File.ReadAllText(Path.Combine(root,"backend/contracts/csharp-bounded-profile-v5.json"))))
        {
            var value=profile.RootElement;var shapes=value.GetProperty("dataShapes");
            if(value.GetProperty("profile").GetString()!=PlayerAnalyzer.Profile||value.GetProperty("guardVersion").GetString()!=CSharpCandidate.GuardVersion||
                shapes.GetProperty("tupleMaxElements").GetInt32()!=ValueShapes.MaxTupleElements||shapes.GetProperty("structMaxFields").GetInt32()!=ValueShapes.MaxFields||
                shapes.GetProperty("arrayMaxRank").GetInt32()!=ValueShapes.MaxRank||shapes.GetProperty("arrayMaxDepth").GetInt32()!=ValueShapes.MaxArrayDepth)throw new Exception("v5 profile drift.");
            checks.Add("versioned data shape limits agree with analyzer");
        }
        string Source(string body,string extra="") => "using System.Collections.Generic;public class Player { public void Initialize(int n,int c,int r){}public string GetName(){return \"data\";}public int MoveNext(int[] map,int position,int[] items){"+body+"}"+extra+"}";
        const string Node="public struct Node { public int X;public int Y;public string Label;}";
        void Analyze(string label,string source,bool allowed)
        {
            var result=PlayerAnalyzer.Analyze(source);
            if(result.StaticPassed!=allowed) throw new Exception(label+": "+JsonSerializer.Serialize(result.Diagnostics));
            checks.Add(label);
        }
        CSharpCandidate Ready(string source)
        {
            Analyze("analysis: "+checks.Count,source,true);
            var value=CSharpCandidate.Prepare(source);
            if(value.Construct().Status!="ok"||value.Initialize(0,8,8).Status!="ok"||value.GetName().Status!="ok") throw new Exception("Initialization failed.");
            return value;
        }
        void Execute(string label,string body,string extra="",int expected=3)
        {
            using var candidate=Ready(Source(body,extra));
            var result=candidate.MoveNext(new int[64],0,[-1,-1,-1,-1]);
            if(result.Status!="ok"||(int?)result.Value!=expected) throw new Exception(label+": "+JsonSerializer.Serialize(result));
            checks.Add(label);
        }
        Execute("named tuples and helper return", "var p=Point();return p.X+p.Y;", "(int X,int Y) Point(){return (1,2);}");
        Execute("tuple deconstruction", "var p=(1,2);var (x,y)=p;return x+y;");
        Execute("struct object initializer and default", "Node a=new Node { X=1,Y=2,Label=\"ok\"};Node b=default(Node);return a.X+a.Y+b.X;",Node);
        // A separate global declaration is allowed in the same source file.
        var global=Source("Cell c=new Cell();c.X=3;return c.X;")+"public struct Cell {public int X;}";
        using(var candidate=Ready(global)) { if((int?)candidate.MoveNext([0],0,[-1,-1,-1,-1]).Value!=3)throw new Exception("Global struct failed.");checks.Add("global struct execution"); }
        Execute("tuple queue and struct list", "var q=new Queue<(int X,int Y)>();q.Enqueue((1,2));var p=q.Dequeue();var l=new List<Node>();l.Add(new Node {X=p.X,Y=p.Y});return l[0].X+l[0].Y;",Node);
        Execute("struct dictionary and priority queue", "var d=new Dictionary<int,Node>();d.Add(1,new Node {X=1,Y=2});var q=new PriorityQueue<Node,int>();q.Enqueue(d[1],4);var n=q.Dequeue();return n.X+n.Y;",Node);
        Execute("generic list remove", "var l=new List<(int,int)>();l.Add((0,0));l.Add((1,2));l.RemoveAt(0);return l[0].Item1+l[0].Item2;");
        Execute("rectangular ranks 2/3/4 and lengths", "int[,] a=new int[2,3];int[,,] b=new int[2,2,2];int[,,,] c=new int[1,1,1,1];a[1,2]=1;b[1,1,1]=2;return a[1,2]+b[1,1,1]+c[0,0,0,0];");
        Execute("dimension expressions evaluated exactly once", "int n=1;int[,] a=new int[n++,n++];return n==3&&a.GetLength(0)==1&&a.GetLength(1)==2?3:0;");
        Execute("rectangular inferred and declaration initializers", "int[,] a=new int[,]{{0,1},{2,3}};int[,] b={{3,2},{1,0}};return a[1,1]+b[1,1];");
        Execute("jagged arrays and nested initializer guards", "int[][] a=new int[2][];a[0]=new int[]{1,2};a[1]=new int[]{0};return a[0][0]+a[0][1];");
        Execute("jagged implicit initializer", "var a=new[]{new[]{1,2},new[]{0}};return a[0][0]+a[0][1];");
        Execute("aggregate arrays", "Node[] a=new Node[2];a[0]=new Node{X=1,Y=2};(int,int)[,] b=new (int,int)[1,1];b[0,0]=(a[0].X,a[0].Y);return b[0,0].Item1+b[0,0].Item2;",Node);
        Execute("rectangular foreach is guarded", "int[,] a={{1,2}};int sum=0;foreach(int value in a)sum=sum+value;return sum;");
        Execute("bounded zero dimension", "int n=1000;var a=new int[n,n,0];return a.Length==0?3:0;");
        using(var candidate=Ready(File.ReadAllText(Path.Combine(root,"backend/samples/csharp/structured-bfs.cs"))))
        {
            var map=new int[64];map[63]=10;var result=candidate.MoveNext(map,0,[-1,-1,-1,-1]);
            if(result.Status!="ok"||(int?)result.Value!=2)throw new Exception("Structured BFS failed: "+JsonSerializer.Serialize(result));
            checks.Add("structured BFS finds reachable coin");
        }
        foreach(var body in new[]{"int n=2048;var a=new int[n,n];return 0;","long n=2147483647;var a=new int[n,n,n,n];return 0;","int n=1048576;var a=new int[n,n,0];return 0;"})
        {
            using var candidate=Ready(Source(body));var result=candidate.MoveNext([0],0,[-1,-1,-1,-1]);
            if(result.Status!="operation-limit"||result.LimitCode!="array-elements"||result.Line is not >0)throw new Exception("Dimension bound bypass: "+JsonSerializer.Serialize(result));
            checks.Add("product bound before allocation");
        }
        var wide="public struct Wide {"+string.Join("",Enumerable.Range(0,32).Select(i=>"public double F"+i+";"))+"}";
        foreach(var body in new[]{"var a=new Wide[200000];return 0;","var a=new Wide[1000,200];return 0;","var a=new List<Wide>(65536);return 0;"})
        {
            using var candidate=Ready(Source(body,wide));candidate.ExperimentalAllocationBudgetBytes=1024*1024;
            var result=candidate.MoveNext([0],0,[-1,-1,-1,-1]);
            if(result.Status!="operation-limit"||result.LimitCode!="call-allocation-bytes")throw new Exception("Aggregate allocation escaped: "+JsonSerializer.Serialize(result));
            checks.Add("aggregate bytes checked before allocation");
        }
        using(var candidate=Ready(Source("var q=new Queue<Wide>();for(int i=0;i<65536;i++)q.Enqueue(new Wide());return 0;",wide)))
        {
            candidate.ExperimentalAllocationBudgetBytes=1024*1024;var result=candidate.MoveNext([0],0,[-1,-1,-1,-1]);
            if(result.Status!="operation-limit"||result.LimitCode!="call-allocation-bytes")throw new Exception("Generic collection growth escaped budget.");
            checks.Add("generic collection growth guarded");
        }
        using(var candidate=Ready(Source("var q=new Queue<(int,int)>();for(int i=0;i<=65536;i++)q.Enqueue((i,i));return 0;")))
        {
            var result=candidate.MoveNext([0],0,[-1,-1,-1,-1]);
            if(result.Status!="operation-limit"||result.LimitCode!="collection-count")throw new Exception("Generic collection count escaped bound.");
            checks.Add("generic collection count guarded");
        }
        foreach(var extra in new[]{"class Helper{}","struct Bad {public int X;public Bad(int x){X=x;}}","struct Bad {public int X {get;set;}}","struct Bad {public int X;public int F(){return X;}}","struct Bad {public int[] X;}","struct Bad {public static int X;}","struct Bad<T> {public int X;}","struct Bad {public object X;}"}) Analyze("unsafe shape rejected",Source("return -1;",extra),false);
        foreach(var body in new[]{"var a=(new int[2],1);return 0;","var a=new HashSet<Node>();return 0;","var a=new Dictionary<Node,int>();return 0;","var a=new List<Node>();return a.Contains(new Node())?0:1;","object x=new Node();return 0;","var a=new int[1,1,1,1,1];return 0;","(object x,int y)=(1,2);return 0;","var (x,y)=(map,1);return 0;","var p=(1,2,3,4,5,6,7,8);return 0;"}) Analyze("unsupported aggregate operation rejected",Source(body,Node),false);
        using(var candidate=Ready(Source("if(position==1)while(true){var p=(1,2);state.X=p.Item1;visited[0,0]=true;}return state.X==1&&visited[0,0]?3:0;",Node+"Node state;bool[,] visited=new bool[1,1];")))
        {
            var timeout=candidate.MoveNext([0,0],1,[-1,-1,-1,-1]);var next=candidate.MoveNext([0,0],0,[-1,-1,-1,-1]);
            if(timeout.Status!="timeout"||!timeout.ExecutionSettled||next.Status!="ok"||next.InstanceId!=timeout.InstanceId||(int?)next.Value!=3) throw new Exception("Aggregate timeout/reuse failed.");
            checks.Add("500ms timeout preserves instance and fields");
        }
        Console.Write(JsonSerializer.Serialize(new {profile=PlayerAnalyzer.Profile,checks,passed=true},new JsonSerializerOptions{WriteIndented=true}));
    }
}
