using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;

namespace CoinHunter.Operations.Api.Services;

public interface ITournamentExecutionGateway
{
    Task<GameRecordHeader?> Record(Guid executionId, CancellationToken token);
    Task<GameStoredResult?> Result(Guid executionId, int version, CancellationToken token);
    Task<GameResultNotification[]> Notifications(CancellationToken token);
    Task Acknowledge(GameResultNotification notice, CancellationToken token);
    Task<JsonObject?> View(Guid executionId, CancellationToken token);
    Task<JsonObject> Prepare(ExecutionRequest request, CancellationToken token);
    Task Start(ExecutionRequest request, CancellationToken token);
    Task Fence(ExecutionRequest request, CancellationToken token);
    Task AcknowledgeExecution(ExecutionRequest request, CancellationToken token);
}

public sealed class TournamentExecutionGateway(ExecutionClient execution) : ITournamentExecutionGateway
{
    public async Task<GameRecordHeader?> Record(Guid executionId, CancellationToken token)
    {
        try
        {
            var response = await execution.Call(HttpMethod.Get, $"/internal/v1/game-records/{executionId}", token: token);
            var record = response["record"]?.Deserialize<GameRecordHeader>(Protocol.JsonOptions)
                ?? throw new InvalidDataException("Missing game record.");
            var ingestion = response["ingestionDetail"]?.Deserialize<GameIngestionState>(Protocol.JsonOptions);
            return record with { Ingestion = ingestion ?? record.Ingestion };
        }
        catch (ServiceFault fault) when (fault.Status == 404) { return null; }
    }
    public async Task<GameStoredResult?> Result(Guid executionId, int version, CancellationToken token)
    {
        try { return await execution.Read<GameStoredResult>($"/internal/v1/game-records/{executionId}/results?version={version}", token); }
        catch (ServiceFault fault) when (fault.Status == 404) { return null; }
    }
    public Task<GameResultNotification[]> Notifications(CancellationToken token) =>
        execution.Read<GameResultNotification[]>("/internal/v1/game-records/notifications?tournamentOnly=true&limit=100", token);
    public async Task Acknowledge(GameResultNotification notice, CancellationToken token) =>
        _ = await execution.Call(HttpMethod.Post, "/internal/v1/game-records/notifications/ack", notice, token);
    public async Task<JsonObject?> View(Guid executionId, CancellationToken token)
    {
        try { return await execution.Call(HttpMethod.Get, $"/internal/v1/matches/{executionId}", token: token); }
        catch (ServiceFault fault) when (fault.Status == 404) { return null; }
    }
    public Task<JsonObject> Prepare(ExecutionRequest request, CancellationToken token) =>
        execution.Call(HttpMethod.Post, "/internal/v1/matches", request, token);
    public async Task Start(ExecutionRequest request, CancellationToken token) =>
        _ = await execution.Call(HttpMethod.Post, $"/internal/v1/matches/{request.MatchId}/start", new StartPayload(request.RequestId), token);
    public async Task Fence(ExecutionRequest request, CancellationToken token) =>
        _ = await execution.Call(HttpMethod.Post, $"/internal/v1/matches/{request.MatchId}/stop", new ExecutionStop(request.RequestId, "server-shutdown", request), token);
    public async Task AcknowledgeExecution(ExecutionRequest request, CancellationToken token)
    {
        try
        {
            // The manager's engine receipt is version 1. The game DB result
            // may have a later correction version with its own notice.
            _ = await execution.Call(HttpMethod.Post, $"/internal/v1/results/{request.MatchId}/ack", new ResultAcknowledgement(request.MatchId, 1), token);
        }
        catch (ServiceFault fault) when (fault.Status == 404) { }
    }
}
