using System.Text.Json;

namespace CoinHunter.Contracts;

public static class CSharpProfiles
{
    public const string Restricted = "csharp-restricted-c1-v5";
    public const string Foundations = "csharp-policy-foundations-v1";
    public const string Policy = "csharp-policy-reset-v1";
    public const string InspectionVersion = "csharp-inspection-v1";
    public const string MappingVersion = "csharp-origin-map-v1";
    public static bool Known(string profile) => profile is Restricted or Foundations or Policy;
    public static bool Resettable(string profile) => profile is Foundations or Policy;
    public static string Guard(string profile) => profile switch
    {
        Restricted => "c2-poll-bounded-v5",
        Foundations => "c2-policy-foundations-v1",
        Policy => "c2-policy-reset-v1",
        _ => throw new ArgumentException("Unknown C# compilation profile.")
    };
}

public sealed record CSharpInspectionDiagnostic(string Code, string Severity, string Category, string Message, int? Line, int? Column)
{public bool MessageTruncated { get; init; }}
// Admission is deliberately not public execution permission. Until stage 5/6,
// candidate reports must not open a gameplay capability, even if samples pass.
public sealed record CSharpInspectionReport(string Version, string Profile, string Compilation, string EssentialRules,
    string Instrumentation, string SampleExecution, string Admission, CSharpInspectionDiagnostic[] Diagnostics)
{
    public int OmittedDiagnostics { get; init; }
    public int TotalDiagnostics=>checked((Diagnostics?.Length??0)+OmittedDiagnostics);
    public int TruncatedMessages=>Diagnostics?.Count(d=>d.MessageTruncated)??0;
    public CSharpInspectionReport Bounded()=>this with
    {
        OmittedDiagnostics=checked(OmittedDiagnostics+Math.Max(0,Diagnostics.Length-CSharpDiagnostics.MaxDiagnostics)),
        Diagnostics=Diagnostics.Take(CSharpDiagnostics.MaxDiagnostics).Select(d=>d with{Message=CSharpDiagnostics.Clip(d.Message,CSharpDiagnostics.MaxDiagnosticMessage),MessageTruncated=d.MessageTruncated||d.Message.Length>CSharpDiagnostics.MaxDiagnosticMessage}).ToArray()
    };
    public bool Valid => Version==CSharpProfiles.InspectionVersion && CSharpProfiles.Known(Profile) &&
        Compilation is "passed" or "failed" or "not-run" && EssentialRules is "passed" or "failed" or "not-run" &&
        Instrumentation is "supported" or "unsupported" or "not-run" && SampleExecution is "passed" or "warning" or "failed" or "unverified" or "not-run" &&
        Admission is "blocked" or "environment-unverified" or "current-policy-required" or "requires-reset-support" or "requires-preflight" or "ready" or "ready-with-warnings" &&
        (Admission is not ("requires-preflight" or "ready" or "ready-with-warnings")||Profile==CSharpProfiles.Policy) &&
        (Admission!="requires-reset-support"||Profile==CSharpProfiles.Foundations) && (Admission!="current-policy-required"||Profile==CSharpProfiles.Restricted) &&
        OmittedDiagnostics>=0 && Diagnostics is not null && OmittedDiagnostics<=int.MaxValue-Diagnostics.Length && Diagnostics.Length<=CSharpDiagnostics.MaxDiagnostics && Diagnostics.All(d=>d is not null && d.Message is not null && d.Message.Length<=CSharpDiagnostics.MaxDiagnosticMessage && d.Severity is "error" or "warning" && d.Category is "syntax" or "essential" or "unsupported" or "performance" or "candidate" && d.Line is null or >=1 && d.Column is null or >=1);
    public bool CanPrepare => Valid && Compilation == "passed" && EssentialRules=="passed" && Instrumentation == "supported" && !Diagnostics.Any(d => d.Severity == "error");
    public bool ExecutionAllowed => Valid && CanPrepare && Profile==CSharpProfiles.Policy &&
        (Admission=="ready"&&SampleExecution=="passed"||Admission=="ready-with-warnings"&&SampleExecution is "passed" or "warning");
}

public sealed record CSharpOriginRange(int Id, string Kind, int OriginalStart, int OriginalLength, int Line, int Column, int GeneratedStart, int GeneratedLength);
public sealed record CSharpSourceMap(string Version, string OriginalHash, string GeneratedHash, int OriginalLength, int GeneratedLength, CSharpOriginRange[] Ranges)
{
    public string Digest() => CSharpArtifactKeys.Hash(JsonSerializer.SerializeToUtf8Bytes(this));
    public void Validate(string sourceHash, CSharpGuardSite[] sites)
    {
        if (Version != CSharpProfiles.MappingVersion || OriginalHash != sourceHash || !CSharpArtifactKeys.Valid(OriginalHash) || !CSharpArtifactKeys.Valid(GeneratedHash) || OriginalLength < 0 || GeneratedLength < 0 || Ranges is null || Ranges.Length != sites.Length)
            throw new InvalidDataException("Source map identity mismatch.");
        for (int index = 0; index < Ranges.Length; index++)
        {
            var range = Ranges[index]; var site = sites[index];
            if (range is null || site is null || range.Id != index || range.Kind != site.Kind || range.Line != site.Line || range.Column != site.Column || range.Line < 1 || range.Column < 1 ||
                range.OriginalStart < 0 || range.OriginalLength < 0 || range.OriginalStart > OriginalLength - range.OriginalLength || range.GeneratedStart < 0 || range.GeneratedLength < 0 || range.GeneratedStart > GeneratedLength-range.GeneratedLength)
                throw new InvalidDataException("Source map range mismatch.");
        }
    }
}

public sealed record CSharpCallResources(long ManagedAllocatedBytes, long? ProcessAllocatedBytes, long SoftWarningBytes,
    long? HardAllocationBytes, int MaximumCallDepth, int PeakCallDepth, bool AllocationWarning);

public sealed record CSharpCallResourcePolicy(long SoftWarningBytes, long HardAllocationBytes, int MaximumCallDepth)
{
    public static CSharpCallResourcePolicy Foundations { get; } = new(8L * 1024 * 1024, 32L * 1024 * 1024, 128);
    public void Validate()
    {
        if (SoftWarningBytes <= 0 || SoftWarningBytes >= HardAllocationBytes || HardAllocationBytes < 65536 || HardAllocationBytes > 512L * 1024 * 1024 || MaximumCallDepth is < 8 or > 512)
            throw new ArgumentException("Invalid C# call resource policy.");
    }
}
