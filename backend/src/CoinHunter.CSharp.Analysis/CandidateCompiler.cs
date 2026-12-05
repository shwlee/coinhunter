using System.Runtime.InteropServices;
using System.Reflection;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using CoinHunter.Contracts;

namespace CoinHunter.CSharp.Analysis;

public sealed record CandidateImage(AnalysisResult Analysis,CSharpToolchain Toolchain,string Key,byte[] Dll,CSharpGuardSite[] GuardSites,CSharpSourceMap SourceMap);
public static class CandidateCompiler
{
    public static CSharpToolchain Describe(string profile=CSharpProfiles.Restricted)
    {
        if(!CSharpProfiles.Known(profile))throw new ArgumentException("Unknown C# compilation profile.");
        var references=new SortedDictionary<string,string>(StringComparer.Ordinal);
        var entry=Assembly.GetEntryAssembly()!.Location;
        var paths=PlayerAnalyzer.References.Value.Select(r=>r.Display!).Concat(new[]{typeof(CSharpCandidate).Assembly.Location,typeof(CSharpArtifactKeys).Assembly.Location,typeof(Compilation).Assembly.Location,typeof(CSharpCompilation).Assembly.Location,entry,Path.ChangeExtension(entry,"deps.json"),Path.ChangeExtension(entry,"runtimeconfig.json")}).Where(File.Exists);
        foreach(var path in paths.Distinct()) {using var file=File.OpenRead(path);references[Path.GetFileName(path)]=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).ToLowerInvariant();}
        var descriptor=new CSharpToolchain("","authoring-policy-v1",profile,PlayerAnalyzer.Version,CSharpProfiles.Guard(profile),typeof(CSharpCompilation).Assembly.GetName().Version!.ToString(),Environment.Version.ToString(),RuntimeInformation.OSDescription,RuntimeInformation.ProcessArchitecture.ToString(),references);
        return descriptor with{Key=CSharpArtifactKeys.Toolchain(descriptor)};
    }
    public static CandidateImage Compile(string source,CancellationToken token=default,string profile=CSharpProfiles.Restricted)
    {
        var analysis=PlayerAnalyzer.Analyze(source,token,profile);
        if(!analysis.StaticPassed)throw new ArgumentException("Source did not pass the candidate policy.");
        var toolchain=Describe(profile);var key=CSharpArtifactKeys.Build(analysis.SourceHash,toolchain.Key);
        var tree=CSharpSyntaxTree.ParseText(source,new CSharpParseOptions(LanguageVersion.CSharp12),cancellationToken:token);
        var original=CSharpCompilation.Create("Original",[tree,PlayerDebugSdk.Tree],PlayerAnalyzer.References.Value,new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var rewriter=new BudgetRewriter(original.GetSemanticModel(tree),CSharpProfiles.Resettable(profile));var rewritten=rewriter.Visit(tree.GetRoot(token))!;
        var sourceMap=rewriter.SourceMap(source,analysis.SourceHash,rewritten);
        var output=CSharpSyntaxTree.Create((Microsoft.CodeAnalysis.CSharp.Syntax.CompilationUnitSyntax)rewritten,(CSharpParseOptions)tree.Options);
        var references=PlayerAnalyzer.References.Value.Append(MetadataReference.CreateFromFile(typeof(BudgetGuard).Assembly.Location));
        var inspectionHash=CSharpArtifactKeys.Hash(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(analysis.Inspection));
        var binding=CSharpSyntaxTree.ParseText(string.Join("\n",new[]{("coinhunter.source",analysis.SourceHash),("coinhunter.mapping",sourceMap.Digest()),("coinhunter.profile",profile),("coinhunter.inspection",inspectionHash)}.Select(pair=>$"[assembly: global::System.Reflection.AssemblyMetadataAttribute(\"{pair.Item1}\",\"{pair.Item2}\")]")),(CSharpParseOptions)tree.Options);
        var compilation=CSharpCompilation.Create("Guarded_"+key,[output,binding],references,new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,optimizationLevel:OptimizationLevel.Release,allowUnsafe:false,deterministic:true));
        using var image=new MemoryStream();var emitted=compilation.Emit(image,cancellationToken:token);
        if(!emitted.Success)throw new InvalidOperationException("Generated compilation failed: "+string.Join("; ",emitted.Diagnostics.Where(d=>d.Severity==DiagnosticSeverity.Error).Select(d=>d.Id)));
        return new(analysis,toolchain,key,image.ToArray(),rewriter.Sites.Select(s=>new CSharpGuardSite(s.Kind,s.Line,s.Column)).ToArray(),sourceMap);
    }
}
