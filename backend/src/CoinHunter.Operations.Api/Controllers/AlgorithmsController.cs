using System.Globalization;
using System.Text.Json.Nodes;
using CoinHunter.Infrastructure.Storage;
using CoinHunter.Operations.Api.Services;
using CoinHunter.Contracts;
using CoinHunter.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace CoinHunter.Operations.Api.Controllers;

[ApiController]
public sealed class AlgorithmsController(SessionService sessions, AccountService accounts, RequestInput input, GameContent content, StorageSettings storage, MatchService matches, AlgorithmValidationService validation, AlgorithmLanguages languages) : ControllerBase
{
    [HttpGet("/api/algorithm-assistant/contract")]
    public async Task<IActionResult> Contract([FromQuery] string language = "javascript")
    {
        await sessions.Require(HttpContext);
        languages.Require(language, true);
        return Ok(content.ContractFor(language,languages.PolicySelected));
    }
    [HttpGet("/api/algorithms")]
    public async Task<IActionResult> List([FromQuery] int? limit = null, [FromQuery] int? offset = null)
    {
        var user = await sessions.Require(HttpContext);
        var page = ListPage(limit, offset);
        var list = await accounts.Algorithms(user.Text("id"), page);
        return page is null ? Ok(new { algorithms = list.Items }) : Ok(new { algorithms = list.Items, list.NextOffset });
    }
    [HttpPost("/api/algorithms")]
    [HttpPut("/api/algorithms/{id:guid}")]
    public async Task<IActionResult> Save(Guid? id = null)
    {
        var user = await sessions.Require(HttpContext); string name; int revision; SourceReference source;
        var original = id.HasValue ? await accounts.Algorithm(user.Text("id"), id.Value.ToString()) : null;
        string language;
        if (RequestInput.IsSource(Request))
        {
            language = Request.Query["language"].Count == 0 ? original?.Text("language", "javascript") ?? "javascript" : Request.Query["language"].ToString();
            languages.Require(language, true);
            if (original is not null && original.Text("language", "javascript") != language) throw new ServiceFault(409, "언어를 변경한 코드는 새 알고리즘으로 저장하세요.");
            name = Request.Query["name"].ToString(); revision = int.TryParse(Request.Query["revision"], out var version) ? version : 0;
            source = await input.Upload(Request, accounts.Sources, language);
        }
        else
        {
            var json = await RequestInput.Json(Request, 2 * 1024 * 1024); name = json.Text("name"); revision = json.Int("revision");
            language = json.Text("language", original?.Text("language", "javascript") ?? "javascript");
            languages.Require(language, true);
            if (original is not null && original.Text("language", "javascript") != language) throw new ServiceFault(409, "언어를 변경한 코드는 새 알고리즘으로 저장하세요.");
            source = await RequestInput.Inline(json, accounts.Sources, language);
        }
        JsonObject result;
        try
        {
            result = await accounts.Save(user.Text("id"), id?.ToString(), name, revision, source.SourceKey, source.Sha256, language);
        }
        catch (Exception error) when (error is not ServiceFault { Code: ServiceFault.StorageCommitUncertain })
        {
            await accounts.Sources.Delete(source.SourceKey, language);
            throw;
        }
        await validation.Queue(user.Text("id"), result, source.SourceKey);
        return StatusCode(id.HasValue ? 200 : 201, result);
    }
    [HttpDelete("/api/algorithms/{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var user = await sessions.Require(HttpContext);
        if (!int.TryParse(Request.Query["revision"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var revision) || revision < 1)
            throw new ServiceFault(400, "삭제할 알고리즘의 리비전을 1 이상의 정수로 지정하세요.", "invalid_algorithm_revision");
        await accounts.SoftDeleteAlgorithm(user.Text("id"), id.ToString(), revision);
        return Ok(new { ok = true });
    }
    [HttpGet("/api/algorithms/{id:guid}")]
    public async Task<IActionResult> Get(Guid id)
    {
        var user = await sessions.Require(HttpContext); var item = await accounts.Algorithm(user.Text("id"), id.ToString()); var metadata = JsonData.Metadata(item);
        if (Request.Query["metadata"] != "1")
        {
            await using var file = accounts.Sources.Open(Guid.Parse(item.Text("sourceKey")), item.Text("language", "javascript"));
            if (file.Length > 2 * 1024 * 1024) throw new ServiceFault(413, "큰 코드는 코드 파일 다운로드 경로를 사용하세요.");
            using var reader = new StreamReader(file); metadata["source"] = await reader.ReadToEndAsync(HttpContext.RequestAborted);
        }
        return Ok(metadata);
    }
    [HttpPost("/api/algorithms/{id:guid}/validate")]
    public async Task<IActionResult> Recheck(Guid id)
    {
        var user = await sessions.Require(HttpContext);
        var item = await accounts.Algorithm(user.Text("id"), id.ToString());
        languages.Require(item.Text("language", "javascript"), true);
        await validation.Queue(user.Text("id"), item, Guid.Parse(item.Text("sourceKey")));
        return Ok(JsonData.Metadata(item));
    }
    [HttpGet("/api/algorithms/{id:guid}/source")]
    public async Task<IActionResult> Source(Guid id)
    {
        var user = await sessions.Require(HttpContext); var item = await accounts.Algorithm(user.Text("id"), id.ToString());
        var metadata = JsonData.Metadata(item);
        // Debug logs/diagnostics belong in the JSON endpoint, never in HTTP headers.
        if (metadata["validation"] is JsonObject state)
        {
            state["detailsAvailable"]=state["diagnostic"] is not null||state["inspection"] is not null||state["sampleFailures"] is not null;
            state.Remove("diagnostic");state.Remove("inspection");state.Remove("sampleFailures");
        }
        Response.Headers["X-Coinhunter-Metadata"] = Uri.EscapeDataString(metadata.ToJsonString());
        return File(accounts.Sources.Open(Guid.Parse(item.Text("sourceKey")), item.Text("language", "javascript")), "text/plain; charset=utf-8");
    }
    [HttpPost("/api/algorithms/validate")]
    [HttpPost("/api/game/validate")]
    public async Task<IActionResult> Validate()
    {
        var user = Request.Path.Value == "/api/algorithms/validate" ? await sessions.Require(HttpContext) : await sessions.Current(HttpContext);
        var scope = new ExecutionScope { Kind = user is null ? "guest" : "user", SubjectId = Guid.Parse(user?.Text("id") ?? sessions.Guest(HttpContext)) };
        var exchange = new FileSourceStore(storage.ExchangeRoot);
        var json = RequestInput.IsSource(Request) ? null : await RequestInput.Json(Request, 2 * 1024 * 1024);
        var language = json?.Text("language", "javascript") ?? (Request.Query["language"].Count == 0 ? "javascript" : Request.Query["language"].ToString());
        languages.Require(language, user is not null);
        var reference = json is null ? await input.Upload(Request) : await RequestInput.Inline(json, exchange);
        try
        {
            var result = await validation.Check(scope, reference, HttpContext.RequestAborted, language);
            return StatusCode(result.Bool("ok") ? 200 : 400, result);
        }
        finally { System.IO.File.Delete(exchange.PathFor(reference.SourceKey)); }
    }
    [HttpGet("/api/history")]
    public async Task<IActionResult> History([FromQuery] int? limit = null, [FromQuery] string? cursor = null)
    {
        var user = await sessions.Require(HttpContext);
        if (Request.Query.ContainsKey("offset")) throw new ServiceFault(400, "경기 이력의 다음 페이지는 cursor로 요청하세요.");
        if (cursor is null && Request.Query.ContainsKey("cursor")) throw new ServiceFault(400, "경기 이력의 다음 페이지 정보가 올바르지 않습니다.");
        var page = limit is null && cursor is null ? null : new HistoryPage(limit ?? 50, HistoryCursor.Decode(cursor));
        if (page?.After is null)
        {
            try { await matches.Refresh(); } catch (ServiceFault fault) when (fault.Status is 429 or 503) { }
        }
        var list = await accounts.History(user.Text("id"), page);
        return page is null ? Ok(new { history = list.Items }) : Ok(new { history = list.Items, nextCursor = list.NextCursor?.Encode() });
    }

    private static OperationsPage? ListPage(int? limit, int? offset) =>
        limit is null && offset is null ? null : new(offset ?? 0, limit ?? 50);
    [HttpGet("/api/example")]
    public async Task<IActionResult> Example([FromQuery] string language = "javascript")
    {
        languages.Require(language, language == "javascript" || await sessions.Current(HttpContext) is not null);
        var source = language == "csharp" ? await System.IO.File.ReadAllTextAsync(Path.Combine(storage.BackendRoot, "samples/csharp/nearest-coin.cs"), HttpContext.RequestAborted) : content.Value.Text("example");
        return File(System.Text.Encoding.UTF8.GetBytes(source), "text/plain; charset=utf-8", "nearest-coin" + (language == "csharp" ? ".cs" : ".js"));
    }
}
