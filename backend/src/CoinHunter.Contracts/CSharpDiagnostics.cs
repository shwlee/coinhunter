namespace CoinHunter.Contracts;

// Shared wire bounds keep useful feedback available for large/invalid sources.
// These are diagnostic limits, never source-file or algorithm size limits.
public static class CSharpDiagnostics
{
    public const int MaxDiagnostics=20;
    public const int MaxDiagnosticMessage=160;
    public const int MaxRuntimeMessage=256;
    public const int MaxLogs=8;
    public const int MaxLogCharacters=256;
    public static string Clip(string text,int limit)
    {
        if(text.Length<=limit)return text;
        if(limit>0&&char.IsHighSurrogate(text[limit-1])&&char.IsLowSurrogate(text[limit]))limit--;
        return text[..limit];
    }
}

public sealed record CSharpCallDiagnostic(string? ErrorType,string? Message,int? LastGuardLine,int? LastGuardColumn,
    string[] Logs,int DroppedLogs,bool ReuseAllowed)
{
    public int TruncatedLogs { get; init; }
    public bool Valid => (ErrorType is null || ErrorType.Length is >=1 and <=80 && ErrorType.All(c=>char.IsAsciiLetterOrDigit(c))) &&
        (Message is null || Message.Length<=CSharpDiagnostics.MaxRuntimeMessage) &&
        (LastGuardLine is null && LastGuardColumn is null || LastGuardLine is >=1 && LastGuardColumn is >=1) &&
        Logs is not null && Logs.Length<=CSharpDiagnostics.MaxLogs && Logs.All(log=>log is not null&&log.Length<=CSharpDiagnostics.MaxLogCharacters) && DroppedLogs>=0 && TruncatedLogs>=0 && TruncatedLogs<=Logs.Length;
    public static CSharpCallDiagnostic Create(string? errorType,string? message,int? line,int? column,string[] logs,int dropped,bool reusable)
    {
        var shown=logs.Take(CSharpDiagnostics.MaxLogs).ToArray();
        return new(errorType,message is null?null:CSharpDiagnostics.Clip(message,CSharpDiagnostics.MaxRuntimeMessage),line,column,
            shown.Select(log=>CSharpDiagnostics.Clip(log,CSharpDiagnostics.MaxLogCharacters)).ToArray(),checked(dropped+logs.Length-shown.Length),reusable)
            {TruncatedLogs=shown.Count(log=>log.Length>CSharpDiagnostics.MaxLogCharacters)};
    }
}
