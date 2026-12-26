using System.Text.Json;
using System.Text.Json.Nodes;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Operations.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace CoinHunter.Operations.Api.Controllers;

[ApiController]
public sealed class TournamentsController(SessionService sessions, TournamentEventService events, ExecutionClient execution) : ControllerBase
{
    private CancellationToken Token => HttpContext.RequestAborted;
    private async Task<Guid> Admin() => Guid.Parse((await sessions.Require(HttpContext, true)).Text("id"));
    private async Task<T> ReadInput<T>(int limit = 65536) where T : class
    {
        var input = (await RequestInput.Json(Request, limit)).Deserialize<T>(Protocol.JsonOptions);
        if (input is null || !TryValidateModel(input))
            throw new ServiceFault(400, "요청 형식과 필수 값을 확인하세요.", "invalid_request");
        return input;
    }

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
        var userId = Guid.Parse(user.Text("id"));
        return Ok(new { tournament = TournamentEventService.PublicSummary(state), submission = TournamentEventService.MySubmission(state, userId),
            competition = TournamentEventService.PublicCompetition(state, userId) });
    }

    [HttpPost("/api/tournaments/{id:guid}/submissions")]
    public async Task<IActionResult> Submit(Guid id)
    {
        var user = await sessions.Require(HttpContext);
        var input = await ReadInput<TournamentSubmitRequest>();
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
    public async Task<IActionResult> Create()
    {
        var admin = await Admin();
        var input = await ReadInput<TournamentSettingsRequest>();
        return StatusCode(201, TournamentEventService.AdminDetail(await events.Create(admin, input, Token)));
    }

    [HttpGet("/api/admin/tournaments/{id:guid}")]
    public async Task<IActionResult> AdminDetail(Guid id)
    {
        await Admin();
        return Ok(TournamentEventService.AdminDetail(await events.Get(id, true, Token)));
    }

    [HttpGet("/api/admin/tournaments/{id:guid}/operations")]
    public async Task<IActionResult> Operations(Guid id, [FromQuery] string section = "attempts",
        [FromQuery] string state = "all", [FromQuery] int page = 1)
    {
        await Admin();
        return Ok(await events.Operations(id, section, state, page, Token));
    }

    [HttpPost("/api/admin/tournaments/{id:guid}/operations/recheck")]
    public async Task<IActionResult> RecheckTermination(Guid id)
    {
        var administrator = await Admin();
        var input = await ReadInput<MainRetryRequest>();
        await events.RecheckTermination(id, input.ExecutionId, input.RequestId, administrator, Token);
        return Accepted(new { executionId = input.ExecutionId });
    }

    public sealed record ReviewRequest(Guid RequestId, long ExpectedRevision, string Action, string Reason);
    [HttpPost("/api/admin/tournaments/{id:guid}/operations/resolve-review")]
    public async Task<IActionResult> ResolveReview(Guid id)
    {
        var administrator = await Admin();
        var input = await ReadInput<ReviewRequest>();
        await events.ResolveReview(id, input.RequestId, administrator, input.ExpectedRevision, input.Action, input.Reason, Token);
        return Ok(TournamentEventService.AdminDetail(await events.Get(id, true, Token)));
    }

    [HttpGet("/api/admin/tournaments/{id:guid}/bracket/preview")]
    public async Task<IActionResult> PreviewBracket(Guid id, [FromQuery] uint seed)
    { await Admin(); return Ok(await events.PreviewBracket(id, seed, Token)); }

    public sealed record BracketRequest(long ExpectedRevision, uint Seed);
    [HttpPost("/api/admin/tournaments/{id:guid}/bracket/confirm")]
    public async Task<IActionResult> ConfirmBracket(Guid id)
    {
        await Admin();
        var input = await ReadInput<BracketRequest>();
        return Ok(await events.ConfirmBracket(id, input.ExpectedRevision, input.Seed, Token));
    }

    public sealed record QualifierRetryRequest(Guid EntryId, Guid RequestId);
    [HttpPost("/api/admin/tournaments/{id:guid}/qualification/retry")]
    public async Task<IActionResult> RetryQualifier(Guid id)
    {
        var admin = await Admin();
        var input = await ReadInput<QualifierRetryRequest>();
        return StatusCode(202, new { executionId = await events.RetryQualifier(id, input.EntryId, input.RequestId, admin, Token) });
    }

    public sealed record MainRetryRequest(Guid ExecutionId, Guid RequestId);
    [HttpPost("/api/admin/tournaments/{id:guid}/main/retry")]
    public async Task<IActionResult> RetryMain(Guid id)
    {
        var admin = await Admin();
        var input = await ReadInput<MainRetryRequest>();
        return StatusCode(202, new { executionId = await events.RetryMain(id, input.ExecutionId, input.RequestId, admin, Token) });
    }

    [HttpPut("/api/admin/tournaments/{id:guid}/settings")]
    public async Task<IActionResult> SaveSettings(Guid id)
    {
        await Admin();
        await events.SaveSettings(id, await ReadInput<TournamentSettingsRequest>(), Token);
        return Ok(TournamentEventService.AdminDetail(await events.Get(id, true, Token)));
    }

    public sealed record PublicationRequest(bool Published, long ExpectedRevision);
    [HttpPut("/api/admin/tournaments/{id:guid}/publication")]
    public async Task<IActionResult> Publication(Guid id)
    {
        await Admin();
        var input = await ReadInput<PublicationRequest>();
        await events.Publish(id, input.Published, input.ExpectedRevision, Token);
        return Ok(TournamentEventService.AdminDetail(await events.Get(id, true, Token)));
    }

    [HttpPut("/api/admin/tournaments/banner")]
    public async Task<IActionResult> SaveBanner()
    {
        await Admin();
        var banner = await ReadInput<TournamentBanner>(2 * 1024 * 1024 + 4096);
        await events.SetBanner(banner, Token);
        return Ok(new { banner });
    }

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

    [HttpPut("/api/admin/tournaments/{id:guid}/maps/{mapId}/name")]
    public async Task<IActionResult> RenameMap(Guid id, string mapId)
    { await Admin(); return Ok(await events.RenameMap(id, mapId, await RequestInput.Json(Request, 4096), Token)); }

    public sealed record ScheduleRequest(long ExpectedRevision, TournamentMapAssignmentRequest[] Assignments);
    [HttpPut("/api/admin/tournaments/{id:guid}/schedule")]
    public async Task<IActionResult> Schedule(Guid id)
    {
        await Admin();
        var input = await ReadInput<ScheduleRequest>();
        if (input.Assignments is null || input.Assignments.Any(assignment => assignment is null))
            throw new ServiceFault(400, "차전별 맵 배정을 확인하세요.", "invalid_request");
        await events.SaveSchedule(id, input.ExpectedRevision, input.Assignments, Token);
        return Ok(TournamentEventService.AdminDetail(await events.Get(id, true, Token)));
    }

    [HttpPost("/api/admin/tournaments/{id:guid}/tests")]
    public async Task<IActionResult> StartTest(Guid id)
    {
        var admin = await Admin();
        var input = await ReadInput<TournamentTestRequest>();
        return StatusCode(202, new { executionId = await events.StartTest(id, admin, input, Token) });
    }

    [HttpGet("/api/admin/tournaments/{id:guid}/tests/{executionId:guid}")]
    public async Task<IActionResult> TestStatus(Guid id, Guid executionId)
    { await Admin(); return Ok(await events.TestStatus(id, executionId, Token)); }

    [HttpDelete("/api/admin/tournaments/{id:guid}/tests/{executionId:guid}")]
    public async Task<IActionResult> CancelTest(Guid id, Guid executionId)
    {
        var administrator = await Admin();
        await events.CancelTest(id, executionId, administrator, Token);
        return Accepted(new { executionId });
    }

    [HttpGet("/api/admin/tournaments/{id:guid}/tests/{executionId:guid}/recording")]
    public async Task Recording(Guid id, Guid executionId)
    {
        await Admin(); await events.RequireTest(id, executionId, Token);
        await execution.CopyRecording(executionId, Response, Token);
    }
}
