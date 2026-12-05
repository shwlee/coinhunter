using CoinHunter.Contracts;
using CoinHunter.CSharp.Analysis;

internal static class CSharpCollectionChecks
{
    public static void Run()
    {
        int checks=0;
        string Source(string body,string extra="")=>"using System;using System.Collections;using System.Collections.Generic;using System.Linq;public class Player{public void Initialize(int n,int c,int r){}public string GetName(){return \"collections\";}public int MoveNext(int[] map,int position,int[] items){"+body+"}"+extra+"}";
        foreach(var profile in new[]{CSharpProfiles.Restricted,CSharpProfiles.Policy})
        {
            void Execute(string body,string extra="")
            {
                var source=Source(body,extra);
                var analysis=PlayerAnalyzer.Analyze(source,profile:profile);
                if(!analysis.StaticPassed)throw new Exception(body+": "+System.Text.Json.JsonSerializer.Serialize(analysis.Diagnostics));
                using var player=CSharpCandidate.Prepare(source,profile:profile);
                if(player.Construct().Status!="ok"||player.Initialize(0,3,3).Status!="ok")throw new Exception("Setup failed.");
                var call=player.MoveNext([0,10],0,[-1,-1,-1,-1]);
                if(call.Status!="ok"||(int?)call.Value!=3)throw new Exception(body+": "+call);
                checks++;
            }
            Execute("var a=new List<int[]>();a.Add(new[]{1,2});return a[0][0]+a[0][1];");
            Execute("var a=new List<List<int>>();a.Add(new List<int>{1,2});return a[0][0]+a[0][1];");
            Execute("var d=new Dictionary<string,List<int>>();d[\"x\"]=new List<int>{3};if(d.TryGetValue(\"x\",out var value))return value[0];return -1;");
            Execute("var d=new Dictionary<string,int>();d[\"x\"]=1;d[\"x\"]+=2;int n=0;foreach(var entry in d)n=n+entry.Value;return n;");
            Execute("var d=new Dictionary<(int,int),int>{{(1,2),3}};return d[(1,2)];");
            Execute("var q=new Queue<string>();q.Enqueue(\"abc\");if(q.TryDequeue(out var value))return value.Length;return -1;");
            Execute("var q=new PriorityQueue<string,double>();q.Enqueue(\"abc\",0.5);if(q.TryDequeue(out var value,out var priority))return value.Length;return -1;");
            Execute("var set=new HashSet<string>{\"a\",\"b\"};set.UnionWith(new[]{\"c\"});return set.Count;");
            Execute("var a=new List<(int,int)>{(1,2)};return a.Contains((1,2))&&a.IndexOf((1,2))==0&&a.Remove((1,2))?3:0;");
            Execute("var a=new List<int>(new[]{3,1,2});a.Sort();var b=a.ToArray();return b[2];");
            Execute("var d=new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);d.Add(\"KEY\",3);return d[\"key\"];");
            Execute("var d=new SortedDictionary<string,int>();d[\"x\"]=3;return d[\"x\"];");
            Execute("var d=new SortedList<string,object>();((d[\"x\"]))=3;var result=(d[\"x\"]=3);return (int)result;");
            Execute("var d=new Dictionary<string,int>{[\"x\"]=3};return d[\"x\"];");
            Execute("var a=new Stack<int>();a.Push(3);return a.Pop();");
            Execute("var a=new LinkedList<int>();a.AddLast(3);return a.First.Value;");
            Execute("var a=new ArrayList();a.Add(3);return (int)a[0];");
            Execute("var a=new Queue();a.Enqueue(3);return (int)a.Dequeue();");
            Execute("var a=new List<int>{1,2};var e=a.GetEnumerator();int sum=0;while(e.MoveNext())sum=sum+e.Current;return sum;");
            Execute("var a=new System.Collections.ObjectModel.Collection<int>();a.Add(3);return a[0];");
            Execute("var a=new System.Collections.Specialized.NameValueCollection();a.Add(\"x\",\"abc\");return a[\"x\"].Length;");
            Execute("var a=new byte[3];uint n=1;float f=2;decimal m=3;return a.Length==(int)m?(int)(n+f):0;");
            Execute("var d=new Dictionary<Direction,int>();d[Direction.Right]=3;return d[Direction.Right];","enum Direction{Left,Right}");
            Execute("return int.TryParse(\"3\",out var n)?n:0;");
            Execute("var a=(new int[]{3},new List<string>{\"x\"},1,2,3,4,5,6);return a.Item1[0];");
            Execute("Node a=new Node{Values=new List<int>{3}};return a.Values[0];","public struct Node{public List<int> Values;}");
            Execute("var a=new Wide[1];a[0].F159=3;return a[0].F159;","public struct Wide{"+string.Join("",Enumerable.Range(0,160).Select(i=>"public int F"+i+";"))+"}");
            Execute("int"+string.Concat(Enumerable.Repeat("[]",12))+" a=new int[1]"+string.Concat(Enumerable.Repeat("[]",11))+";return a.Length==1?3:0;");
            if(profile==CSharpProfiles.Policy)
                Execute("var q=new Queue<Node>();q.Enqueue(new Node{Value=3});return q.Dequeue().Value;","public class Node{public int Value{get;set;}}");
            Execute("int[,,,,] a=new int[1,1,1,1,1];a[0,0,0,0,0]=3;return a[0,0,0,0,0];");
            Execute("var a=new int[3];Array.Fill(a,3);Array.Sort(a);return a[0];");
            Execute("List<int> a=new(){1,2,3};return a.Max();");
            Execute("Func<int,int> f=value=>value+1;return f(2);");
            Execute("Score f=Add;return f(2);", "int Add(int value)=>value+1; public delegate int Score(int value);");
            Execute("var f=new Score(Add);return f(2);", "int Add(int value)=>value+1; public delegate int Score(int value);");
            Execute("var scores=new List<int>{1,3,2};scores.Sort((a,b)=>b-a);return scores[0];");
            Execute("var helper=new Box<int>(3);return helper.Value;", "public class Box<T>{public Box(T value){Value=value;} public T Value{get;}}");
            Execute("Base helper=new Derived(3);return helper.Value;", "class Base{protected Base(int value){Value=value;} public virtual int Value{get;}} class Derived:Base{public Derived(int value):base(value){} public override int Value=>base.Value;}");
            Execute("var a=new Cell(1)+new Cell(2);return a.Value;", "public readonly record struct Cell(int Value){public static Cell operator +(Cell a,Cell b)=>new Cell(a.Value+b.Value);}");
            Execute("var v=(int)new Cell(3);return v;", "public readonly record struct Cell(int Value){public static explicit operator int(Cell value)=>value.Value;}");
            foreach(var (body,code) in new[]{
                ("var a=new List<int>();a.EnsureCapacity(65537);return 0;","collection-capacity"),
                ("var a=new List<int>();a.Capacity=65537;return 0;","collection-capacity"),
                ("var a=new List<byte>();a.AddRange(new byte[1048576]);return 0;","collection-count"),
                ("var a=new HashSet<int>(Enumerable.Range(0,65537));return 0;","collection-count"),
                ("var a=new SortedSet<int>(Enumerable.Range(0,65537));return 0;","collection-count"),
                ("var a=new string('a',65537);return 0;","string-characters"),
                ("var a=Enumerable.Range(0,9000000).ToArray();return 0;","call-allocation-bytes")})
            {
                using var player=CSharpCandidate.Prepare(Source(body),profile:profile);
                if(profile==CSharpProfiles.Restricted)player.ExperimentalAllocationBudgetBytes=32L*1024*1024;
                player.Construct();player.Initialize(0,3,3);
                var call=player.MoveNext([0],0,[-1,-1,-1,-1]);
                if(call.Status!="operation-limit"||call.LimitCode!=code||call.ReuseAllowed)throw new Exception("Framework resource limit bypass: "+body+" "+call);
                checks++;
            }
            using(var player=CSharpCandidate.Prepare(Source("if(position==1){var q=new List<int[]>();while(true)q.Add(new int[1]);}return 3;"),profile:profile))
            {
                player.Construct();player.Initialize(0,3,3);
                var call=player.MoveNext([0,0],1,[-1,-1,-1,-1],TimeSpan.FromMilliseconds(5));
                if(call.Status!="timeout"||!call.ExecutionSettled||!call.ReuseAllowed)throw new Exception("Collection loop failed to settle: "+call);
                var next=player.MoveNext([0],0,[-1,-1,-1,-1]);
                if(next.Status!="ok"||next.InstanceId!=call.InstanceId)throw new Exception("Collection timeout lost instance.");
                checks++;
            }
            var namespaced=Source("return new Support.Box<int>(3).Value;")
                .Replace("public class Player", "namespace Game { public class Player")+
                "} namespace Support { public class Box<T>{public Box(T value){Value=value;} public T Value {get;}} }";
            using(var player=CSharpCandidate.Prepare(namespaced,profile:profile))
            {
                if(player.Construct().Status!="ok"||player.Initialize(0,3,3).Status!="ok"||
                    (int?)player.MoveNext([0],0,[-1,-1,-1,-1]).Value!=3)
                    throw new Exception("Namespaced Player binding failed.");
                checks++;
            }
            foreach(var (body,extra) in new[]{
                ("Func<int> callback=()=>{while(true){}};return callback();", ""),
                ("return new Holder().Value;", "class Holder{public int Value{get{while(true){}}}}"),
                ("return (int)new Cell();", "struct Cell{public static explicit operator int(Cell value){while(true){}}}"),
                ("var helper=new Holder();return 3;", "class Holder{public Holder(){while(true){}}}")})
            {
                using var player=CSharpCandidate.Prepare(Source(body,extra),profile:profile);
                player.Construct();player.Initialize(0,3,3);
                var call=player.MoveNext([0],0,[-1,-1,-1,-1],TimeSpan.FromMilliseconds(20));
                if(call.Status!="timeout"||!call.ExecutionSettled||!call.ReuseAllowed)
                    throw new Exception("User member timeout did not settle: "+call);
                checks++;
            }
            foreach(var source in new[]{
                "#region Example\n"+Source("return 3;")+"\n#endregion",
                Source("return 3;")+"namespace CoinHunter.CSharp.Analysis { class BudgetGuard{} }",
                Source("return 3;", "class Writer : System.IO.MemoryStream {}")})
            {
                if(PlayerAnalyzer.Analyze(source,profile:profile).StaticPassed)throw new Exception("Restricted declaration admitted: "+source);
                checks++;
            }
            foreach(var body in new[]{"System.Environment.Exit(0);return 0;","System.IO.File.ReadAllText(\"x\");return 0;","System.Threading.Thread.Sleep(1);return 0;","return new object().GetType().GetHashCode();","var x=new List<System.IO.FileInfo>();return 0;","Action callback=GC.Collect;return 0;"})
            {
                if(PlayerAnalyzer.Analyze(Source(body),profile:profile).StaticPassed)throw new Exception("Capability check bypassed: "+body);
                checks++;
            }
        }
        Console.WriteLine("C# collection/type capability checks: "+checks+" passed.");
    }
}
