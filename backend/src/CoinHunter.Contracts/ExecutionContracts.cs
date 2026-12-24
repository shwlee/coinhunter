using System.Text.Json;

namespace CoinHunter.Contracts;

// Internal DTOs, not replacements for the legacy browser JSON. No raw source, credentials or paths.
public sealed record ExecutionScope
{
    public required string Kind { get; init; }
    public required Guid SubjectId { get; init; }
}

public sealed record SourceReference
{
    public required Guid SourceKey { get; init; }
    public required string Sha256 { get; init; }
    public required long ByteLength { get; init; }
}

public sealed record ParticipantRequest
{
    public required int PlayerId { get; init; }
    public required Guid RunId { get; init; }
    public required string Language { get; init; }
    public required SourceReference Source { get; init; }
    public required int StartSlot { get; init; }
    public required string CharacterId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TournamentPlayerReference? Tournament { get; init; }
}

public sealed record TournamentPlayerReference(Guid SlotId, Guid? SubmissionId, Guid? BotId);
public sealed record TournamentExecutionReference(Guid TournamentId, Guid FixtureId, int AttemptNumber, string Purpose, uint Seed);

public sealed record MapSnapshot
{
    public required string Id { get; init; }
    public required int Revision { get; init; }
    public required int Columns { get; init; }
    public required int Rows { get; init; }
    public required int[] Tiles { get; init; }
    // Existing JS settings schema remains authoritative through generated content/parity checks.
    public required JsonElement Settings { get; init; }
}

public sealed record MatchOptions
{
    public required string Mode { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? OpponentName { get; init; }
    public required bool BlackMatter { get; init; }
    public required bool DestroyWalls { get; init; }
}

public sealed record ExecutionRequest
{
    public required int ContractVersion { get; init; }
    public required Guid RequestId { get; init; }
    public required Guid MatchId { get; init; }
    public required ExecutionScope Scope { get; init; }
    public required MapSnapshot Map { get; init; }
    public required ParticipantRequest[] Participants { get; init; }
    public required MatchOptions Options { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TournamentExecutionReference? Tournament { get; init; }
}

public sealed record ExecutionAccepted(Guid MatchId, Guid RequestId, string State);
public sealed record ExecutionStop(Guid RequestId, string Reason, ExecutionRequest? Execution = null);
public sealed record ResultAcknowledgement(Guid MatchId, int ResultVersion);

public sealed record RecordingReference
{
    public required string Status { get; init; }
    public string? Key { get; init; }
    public long DurableThroughSeq { get; init; }
    public string? ReceiptStatus { get; init; }
}

public sealed record ParticipantScore(int PlayerId, int Score);
public sealed record ParticipantOfficialTiming(int PlayerId, Guid RunId, long Invoked, long Measured,
    long Unknown, long MeasuredNs, long? TotalNs);
public sealed record FinalExecutionResult
{
    public required int ContractVersion { get; init; }
    public required Guid MatchId { get; init; }
    public required int ResultVersion { get; init; }
    public required string Outcome { get; init; }
    public required string Reason { get; init; }
    public required ParticipantScore[] Scores { get; init; }
    public ParticipantOfficialTiming[]? OfficialTiming { get; init; }
    public required RecordingReference Recording { get; init; }
    public JsonElement? Snapshot { get; init; }
}

public sealed record EngineEnvelope
{
    public required int ContractVersion { get; init; }
    public required Guid MatchId { get; init; }
    public required Guid MessageId { get; init; }
    public Guid? CorrelationId { get; init; }
    public required string Type { get; init; }
    public required JsonElement Payload { get; init; }
}

public sealed record PreparedPlayer(int PlayerId, Guid RunId, string Name);
public sealed record PreparedPayload(PreparedPlayer[] Players);
public sealed record StartPayload(Guid RequestId);
public sealed record StopPayload(Guid RequestId, string Reason);
public sealed record FailedPayload(string Code, string Stage, string Message);
public sealed record AckPayload(string State);
public sealed record DebugRecord(
    int Player, int Turn, string Status, int Direction, double ElapsedMs, string[] Lines, int Dropped);
// Game is the existing GameState.snapshot shape; no gameplay model is ported in stage 1.
public sealed record SnapshotPayload(long Sequence, JsonElement Game, DebugRecord[] Logs);

public static class ContractValidation
{
    public static bool InitializationFailure(string? reason)
    {
        if (reason is null) return false;
        var parts = reason.Split(':');
        return parts.Length == 2 && parts[0] is ("compile" or "load" or "construct" or "initialize" or "getName") &&
            parts[1] is ("exception" or "timeout" or "invalid-result" or "operation-limit");
    }
    public static void FinalResult(FinalExecutionResult value, ExecutionRequest request, bool privateTiming = false)
    {
        if (value.ContractVersion != Protocol.Version || value.MatchId != request.MatchId ||
            value.ResultVersion != 1 || value.Outcome is not ("finished" or "aborted" or "failed") ||
            string.IsNullOrWhiteSpace(value.Reason) ||
            value.Recording is null || value.Recording.Status is not ("complete" or "partial" or "failed") ||
            value.Recording.DurableThroughSeq < 0 || value.Scores is null ||
            value.Recording.Key is { } key && (!Guid.TryParse(key, out var matchId) || matchId != request.MatchId) ||
            value.Snapshot is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null) })
            throw new InvalidDataException("Invalid final result.");

        var participants = request.Participants.ToDictionary(p => p.PlayerId);
        var scores = new HashSet<int>();
        foreach (var score in value.Scores)
            if (score is null || !participants.ContainsKey(score.PlayerId) || !scores.Add(score.PlayerId) || score.Score < 0)
                throw new InvalidDataException("Invalid result score.");
        if (value.Outcome == "finished" && scores.Count != participants.Count)
            throw new InvalidDataException("Incomplete result scores.");

        if (value.OfficialTiming is not { } timing) return; // Older receipts have no observations.
        var seen = new HashSet<int>();
        const long max = OfficialCallTiming.MaxSafeInteger;
        foreach (var observation in timing)
        {
            if (observation is null || !participants.TryGetValue(observation.PlayerId, out var player) ||
                player.RunId != observation.RunId || !seen.Add(observation.PlayerId) ||
                !privateTiming && request.Options.Mode == "public-duel" && observation.PlayerId == 1 ||
                observation.Invoked is < 0 or > max || observation.Measured < 0 ||
                observation.Measured > observation.Invoked || observation.Unknown is < 0 or > max ||
                observation.Unknown > max - observation.Invoked ||
                observation.MeasuredNs is < 0 or > max || observation.Measured == 0 && observation.MeasuredNs != 0)
                throw new InvalidDataException("Invalid official timing result.");
            long? expected = observation.Unknown == 0 && observation.Invoked == observation.Measured
                ? observation.MeasuredNs : null;
            if (observation.TotalNs != expected)
                throw new InvalidDataException("Invalid official timing total.");
        }
        if (value.Outcome == "finished" &&
            seen.Count != participants.Count - (!privateTiming && request.Options.Mode == "public-duel" ? 1 : 0))
            throw new InvalidDataException("Incomplete official timing result.");
    }

    public static void Envelope(EngineEnvelope value)
    {
        if (value.ContractVersion != Protocol.Version || value.MatchId == Guid.Empty ||
            value.MessageId == Guid.Empty || value.CorrelationId == Guid.Empty ||
            !Protocol.MessageTypes.Contains(value.Type) || value.Payload.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Invalid engine envelope or unsupported contract version.");
    }

    public static void Execution(ExecutionRequest value,bool allowCSharpCandidate=false)
    {
        if (value.ContractVersion != Protocol.Version || value.MatchId == Guid.Empty ||
            value.RequestId == Guid.Empty || value.Scope is null || value.Map is null ||
            value.Options is null || value.Participants is null ||
            value.Scope.Kind is not ("user" or "guest") || value.Scope.SubjectId == Guid.Empty ||
            value.Map.Columns is < 4 or > 40 || value.Map.Rows is < 4 or > 30 ||
            value.Map.Revision < 1 || string.IsNullOrWhiteSpace(value.Map.Id) ||
            value.Map.Tiles is null || value.Map.Tiles.Length != value.Map.Columns * value.Map.Rows ||
            value.Map.Settings.ValueKind != JsonValueKind.Object ||
            value.Participants.Length is < 1 or > 4 || value.Participants.Any(p => p is null) ||
            value.Options.Mode is not ("practice" or "duel" or "public-duel" or "tournament"))
            throw new InvalidDataException("Invalid immutable execution request.");
        if (value.Options.Mode != "practice" && (value.Scope.Kind != "user" || value.Participants.Length < 2))
            throw new InvalidDataException("Duel requires an authenticated owner and at least two participants.");
        if (value.Options.Mode == "public-duel" && string.IsNullOrWhiteSpace(value.Options.OpponentName))
            throw new InvalidDataException("A registered opponent requires a display name.");
        if ((value.Options.Mode == "tournament") != (value.Tournament is not null))
            throw new InvalidDataException("Tournament execution identity is required only for tournament mode.");
        if (value.Tournament is { } tournament &&
            (tournament.TournamentId == Guid.Empty || tournament.FixtureId == Guid.Empty ||
             tournament.AttemptNumber < 1 || tournament.Purpose is not ("official" or "test") ||
             value.Scope.Kind != "user" || value.Participants.Length is not (2 or 4) ||
             value.Participants.Any(p => p.Tournament is not { } slot || slot.SlotId == Guid.Empty ||
                 (slot.SubmissionId.HasValue == slot.BotId.HasValue) || slot.SubmissionId == Guid.Empty || slot.BotId == Guid.Empty) ||
             value.Participants.Select(p => p.Tournament!.SlotId).Distinct().Count() != value.Participants.Length ||
             value.Participants.All(p => p.Tournament!.BotId.HasValue)))
            throw new InvalidDataException("Invalid tournament participant or execution identity.");
        if (value.Tournament is null && value.Participants.Any(p => p.Tournament is not null))
            throw new InvalidDataException("Unexpected tournament participant identity.");
        if (value.Participants.Select(p => p.PlayerId).Order().Where((id, index) => id != index).Any() ||
            value.Participants.Select(p => p.RunId).Distinct().Count() != value.Participants.Length ||
            value.Participants.Select(p => p.StartSlot).Distinct().Count() != value.Participants.Length)
            throw new InvalidDataException("Participant identities or slots are invalid.");
        foreach (var player in value.Participants)
        {
            if (player.RunId == Guid.Empty || player.StartSlot is < 0 or > 3 ||
                (player.Language != "javascript" && !(allowCSharpCandidate&&value.Scope.Kind=="user"&&player.Language=="csharp")) || string.IsNullOrWhiteSpace(player.CharacterId) ||
                player.Source is null || player.Source.SourceKey == Guid.Empty || player.Source.ByteLength < 0 ||
                player.Source.Sha256 is null || player.Source.Sha256.Length != 64 ||
                player.Source.Sha256.Any(c => !char.IsAsciiHexDigit(c)))
                throw new InvalidDataException("Invalid participant or source reference.");
        }
    }
}
