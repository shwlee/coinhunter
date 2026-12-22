using System.Text.Json.Nodes;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Operations.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace CoinHunter.Operations.Api.Controllers;

[ApiController]
public sealed class TournamentsController(SessionService sessions, TournamentEventService events, ExecutionClient execution) : ControllerBase
{
    private CancellationToken Token => HttpContext.RequestAborted;
    private async Task<Guid> Admin() => Guid.Parse((await sessions.Require(HttpContext, true)).Text("id"));

    [HttpGet("/api/tournaments")]
    public async Task<IActionResult> List()
    {
        await sessions.Require(HttpContext);
        return Ok(new { tournaments = (await events.List(false, Token)).Select(TournamentEventService.PublicSummary) });
    }

    [HttpGet("/api/tournaments/banner")]
    public async Task<IActionResult> Banner()
    {
        await sessions.Require(HttpContext);
        return Ok(new { banner = await events.Banner(false, Token) });
    }

    [HttpGet("/api/tournaments/{id:guid}")]
    public async Task<IActionResult> Detail(Guid id)
    {
        var user = await sessions.Require(HttpContext);
        var state = await events.Get(id, false, Token);
        return Ok(new { tournament = TournamentEventService.PublicSummary(state), submission = TournamentEventService.MySubmission(state, Guid.Parse(user.Text("id"))) });
    }

    [HttpPost("/api/tournaments/{id:guid}/submissions")]
    public async Task<IActionResult> Submit(Guid id, [FromBody] TournamentSubmitRequest input)
    {
        var user = await sessions.Require(HttpContext);
        return Ok(new { submission = await events.Submit(id, Guid.Parse(user.Text("id")), user.Text("nickname", "플레이어"), input, Token) });
    }

    [HttpPost("/api/tournaments/{id:guid}/submissions/{submissionId:guid}/confirm")]
    public async Task<IActionResult> Confirm(Guid id, Guid submissionId)
    {
        var user = await sessions.Require(HttpContext);
        return Ok(new { submission = await events.Confirm(id, Guid.Parse(user.Text("id")), submissionId, Token) });
    }

    [HttpGet("/api/admin/tournaments")]
    public async Task<IActionResult> AdminList()
    {
        await Admin();
        return Ok(new { tournaments = (await events.List(true, Token)).Select(s => new
        { summary = TournamentEventService.PublicSummary(s), revision = s.EventRevision, published = s.Event!.Published }), banner = await events.Banner(true, Token) });
    }

    [HttpPost("/api/admin/tournaments")]
    public async Task<IActionResult> Create([FromBody] TournamentSettingsRequest input) =>
        StatusCode(201, TournamentEventService.AdminDetail(await events.Create(await Admin(), input, Token)));

    [HttpGet("/api/admin/tournaments/{id:guid}")]
    public async Task<IActionResult> AdminDetail(Guid id)
    {
        await Admin();
        return Ok(TournamentEventService.AdminDetail(await events.Get(id, true, Token)));
    }

    [HttpPut("/api/admin/tournaments/{id:guid}/settings")]
    public async Task<IActionResult> SaveSettings(Guid id, [FromBody] TournamentSettingsRequest input)
    {
        await Admin(); await events.SaveSettings(id, input, Token);
        return Ok(TournamentEventService.AdminDetail(await events.Get(id, true, Token)));
    }

    public sealed record PublicationRequest(bool Published, long ExpectedRevision);
    [HttpPut("/api/admin/tournaments/{id:guid}/publication")]
    public async Task<IActionResult> Publication(Guid id, [FromBody] PublicationRequest input)
    {
        await Admin(); await events.Publish(id, input.Published, input.ExpectedRevision, Token);
        return Ok(TournamentEventService.AdminDetail(await events.Get(id, true, Token)));
    }

    [HttpPut("/api/admin/tournaments/banner")]
    [RequestSizeLimit(2 * 1024 * 1024 + 4096)]
    public async Task<IActionResult> SaveBanner([FromBody] TournamentBanner banner)
    { await Admin(); await events.SetBanner(banner, Token); return Ok(new { banner }); }

    [HttpDelete("/api/admin/tournaments/banner")]
    public async Task<IActionResult> HideBanner()
    { await Admin(); await events.SetBanner(null, Token); return Ok(new { ok = true }); }

    [HttpGet("/api/admin/tournaments/{id:guid}/maps")]
    public async Task<IActionResult> Maps(Guid id)
    { await Admin(); return Ok(await events.Maps(id, Token)); }

    [HttpGet("/api/admin/tournaments/{id:guid}/maps/{mapId}/draft")]
    public async Task<IActionResult> Map(Guid id, string mapId)
    { await Admin(); return Ok(await events.Map(id, mapId, Token)); }

    [HttpPost("/api/admin/tournaments/{id:guid}/maps")]
    [HttpPut("/api/admin/tournaments/{id:guid}/maps/{mapId}/draft")]
    public async Task<IActionResult> SaveMap(Guid id, string? mapId = null)
    { await Admin(); return Ok(await events.SaveMap(id, mapId, await RequestInput.Json(Request), Token)); }

    public sealed record ScheduleRequest(long ExpectedRevision, TournamentMapAssignmentRequest[] Assignments);
    [HttpPut("/api/admin/tournaments/{id:guid}/schedule")]
    public async Task<IActionResult> Schedule(Guid id, [FromBody] ScheduleRequest input)
    {
        await Admin(); await events.SaveSchedule(id, input.ExpectedRevision, input.Assignments, Token);
        return Ok(TournamentEventService.AdminDetail(await events.Get(id, true, Token)));
    }

    [HttpPost("/api/admin/tournaments/{id:guid}/tests")]
    public async Task<IActionResult> StartTest(Guid id, [FromBody] TournamentTestRequest input) =>
        StatusCode(202, new { executionId = await events.StartTest(id, await Admin(), input, Token) });

    [HttpGet("/api/admin/tournaments/{id:guid}/tests/{executionId:guid}")]
    public async Task<IActionResult> TestStatus(Guid id, Guid executionId)
    { await Admin(); return Ok(await events.TestStatus(id, executionId, Token)); }

    [HttpGet("/api/admin/tournaments/{id:guid}/tests/{executionId:guid}/recording")]
    public async Task Recording(Guid id, Guid executionId)
    {
        await Admin(); await events.RequireTest(id, executionId, Token);
        await execution.CopyRecording(executionId, Response, Token);
    }
}
