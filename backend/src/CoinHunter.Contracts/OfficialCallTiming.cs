namespace CoinHunter.Contracts;

public sealed record OfficialCallTiming(bool Invoked, long? ElapsedNs, long ClockFrequencyHz);
