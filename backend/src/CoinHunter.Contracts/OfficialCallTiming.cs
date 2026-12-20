namespace CoinHunter.Contracts;

public sealed record OfficialCallTiming(bool Invoked, long? ElapsedNs, long ClockFrequencyHz)
{
    public const long MaxSafeInteger = 9_007_199_254_740_991;

    public bool ValidFor(double executionMs, bool returned)
    {
        if (ClockFrequencyHz is <= 0 or > MaxSafeInteger || returned && !Invoked ||
            !double.IsFinite(executionMs) || executionMs < 0)
            return false;
        if (ElapsedNs is not { } elapsed) return true;
        return Invoked && elapsed is >= 0 and <= MaxSafeInteger &&
            elapsed <= Math.Ceiling(executionMs * 1_000_000) +
                Math.Min(1000, Math.Ceiling(1_000_000_000d / ClockFrequencyHz));
    }
}
