using System.Text.Json;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Operations.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace CoinHunter.Operations.Api.Controllers;

[ApiController]
[Route("api/tournaments/{id:guid}")]
public sealed class TournamentSpectatingController(SessionService sessions, TournamentSpectatingService spectators, StreamAdmission streams) : ControllerBase
{
    private CancellationToken Token => HttpContext.RequestAborted;
    private async Task<Guid> UserId() => Guid.Parse((await sessions.Require(HttpContext)).Text("id"));

    [HttpGet("bracket")]
    public async Task<IActionResult> Bracket(Guid id) => Ok(await spectators.Bracket(id, await UserId(), Token));

    [HttpGet("qualification")]
    public async Task<IActionResult> Qualification(Guid id, [FromQuery] int page = 1) =>
        Ok(await spectators.Qualification(id, await UserId(), page, Token));

    [HttpGet("games")]
    public async Task<IActionResult> Games(Guid id, [FromQuery] string state = "live", [FromQuery] int page = 1) =>
        Ok(await spectators.Games(id, await UserId(), state, page, Token));

    [HttpGet("games/{executionId:guid}")]
    public async Task<IActionResult> Game(Guid id, Guid executionId) =>
        Ok((await spectators.Require(id, executionId, await UserId(), Token)).Game);

    [HttpGet("games/{executionId:guid}/replay")]
    public async Task Replay(Guid id, Guid executionId, [FromQuery] int? offset = null, [FromQuery] double? atMs = null)
    {
        var user = await UserId();
        using var lease = streams.EnterReplay("user" + user);
        var binding = await spectators.Require(id, executionId, user, Token);
        var page = await spectators.Replay(binding, offset, atMs, Token);
        if (await UserId() != user) throw new ServiceFault(401, "로그인이 필요합니다.");
        var current = await spectators.Require(id, executionId, user, Token);
        if (!current.Game.ReplayAvailable || current.Game.ReviewRequired || current.Game.ResultVersion != page.ResultVersion)
            throw new ServiceFault(409, "공식 경기 결과가 변경되었습니다.", "replay_changed");

        // Keep the replay lease through serialization and response flushing.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            Response.ContentType = "application/json; charset=utf-8";
            await JsonSerializer.SerializeAsync(Response.Body, page, Protocol.JsonOptions, deadline.Token);
            await Response.Body.FlushAsync(deadline.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException) { HttpContext.Abort(); }
    }

    private async Task Send(string name, object payload)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        await Response.WriteAsync($"event: {name}\ndata: {JsonSerializer.Serialize(payload, Protocol.JsonOptions)}\n\n", deadline.Token);
        await Response.Body.FlushAsync(deadline.Token);
    }

    [HttpGet("games/{executionId:guid}/events")]
    public async Task Events(Guid id, Guid executionId)
    {
        var user = await UserId();
        using var lease = streams.EnterSpectator("user" + user);
        var binding = await spectators.Require(id, executionId, user, Token);
        using var subscription = spectators.Subscribe(executionId);
        Response.ContentType = "text/event-stream";
        Response.Headers["X-Accel-Buffering"] = "no";
        int sequence = -1;
        string previous = "";
        var nextCheck = DateTimeOffset.UtcNow;
        var heartbeat = nextCheck;
        try
        {
            while (!Token.IsCancellationRequested)
            {
                if (DateTimeOffset.UtcNow >= nextCheck)
                {
                    if ((await sessions.Current(HttpContext))?.Text("id") != user.ToString())
                    {
                        await Send("status", new { state = "unauthorized", terminal = true });
                        break;
                    }
                    try { binding = await spectators.Require(id, executionId, user, Token); }
                    catch (ServiceFault fault) when (fault.Status == 404)
                    {
                        await Send("status", new { state = "unavailable", terminal = true });
                        break;
                    }
                    nextCheck = DateTimeOffset.UtcNow.AddSeconds(1);
                }
                var update = await spectators.Live(binding, sequence, Token);
                // A long-poll can cross the authorization refresh boundary.
                // Re-check before publishing any frame after that boundary.
                if (DateTimeOffset.UtcNow >= nextCheck)
                {
                    if ((await sessions.Current(HttpContext))?.Text("id") != user.ToString())
                    {
                        await Send("status", new { state = "unauthorized", terminal = true });
                        break;
                    }
                    try { binding = await spectators.Require(id, executionId, user, Token); }
                    catch (ServiceFault fault) when (fault.Status == 404)
                    {
                        await Send("status", new { state = "unavailable", terminal = true });
                        break;
                    }
                    if (binding.Attempt.State == "accepted")
                        update = new("accepted", null, true);
                    nextCheck = DateTimeOffset.UtcNow.AddSeconds(1);
                }
                if (update.Snapshot is { } snapshot)
                {
                    sequence = snapshot.Sequence;
                    await Send("snapshot", snapshot);
                    heartbeat = DateTimeOffset.UtcNow;
                }
                if (update.State != previous || update.Terminal)
                {
                    await Send("status", new { state = update.State, terminal = update.Terminal });
                    previous = update.State;
                    heartbeat = DateTimeOffset.UtcNow;
                }
                if (update.Terminal) break;
                if (DateTimeOffset.UtcNow - heartbeat >= TimeSpan.FromSeconds(15))
                {
                    await Send("heartbeat", new { });
                    heartbeat = DateTimeOffset.UtcNow;
                }
                // An idle execution call waits for change, and publication is
                // capped to a spectator cadence rather than the engine tick.
                await Task.Delay(100, Token);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or IOException) { HttpContext.Abort(); }
        catch (ServiceFault) when (Response.HasStarted)
        {
            if (!Token.IsCancellationRequested)
                try { await Send("status", new { state = "reconnecting", terminal = true }); }
                catch (Exception error) when (error is OperationCanceledException or IOException) { HttpContext.Abort(); }
        }
    }
}
