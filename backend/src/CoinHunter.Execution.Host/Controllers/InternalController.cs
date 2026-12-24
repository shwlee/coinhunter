using CoinHunter.Contracts;
using CoinHunter.Infrastructure;
using CoinHunter.Execution.Host.Services;
using CoinHunter.Infrastructure.Storage;
using Microsoft.AspNetCore.Mvc;

namespace CoinHunter.Execution.Host.Controllers;

[ApiController]
[Route("internal/v1")]
[RequestSizeLimit(Protocol.MaxFrameBytes)]
public sealed class InternalController(ExecutionManager manager, StorageSettings settings, CSharpValidationService csharp, AlgorithmLanguages languages) : ControllerBase
{
    [HttpGet("languages")]
    public IActionResult Languages() => Ok(languages.Describe(csharp.PublicBetaEnabled));
    [HttpGet("status")]
    public IActionResult Status() => Ok(new ExecutionServiceStatus(Protocol.ExecutionService, Protocol.Version, Protocol.Stage, true, ["health", "contracts", "matches", "validations", "recordings"]));
    [HttpGet("contracts")]
    public IActionResult Contracts() => Ok(new { contractVersion = Protocol.Version, routes = ApiCatalog.Internal });
    [HttpGet("resources")]
    public IActionResult Resources() => Ok(manager.ResourceStatus);
    [HttpGet("candidates/csharp/readiness")]
    public IActionResult CSharpReadiness()=>Ok(csharp.Readiness);
    public sealed record CacheMaintenanceRequest(bool? DryRun);
    [HttpPost("candidates/csharp/cache/maintenance")]
    public async Task<IActionResult> MaintainCSharpCache([FromBody] CacheMaintenanceRequest request)
    {
        if(request.DryRun is null)throw new ServiceFault(400,"dryRun을 명시하세요.");
        return Ok(await csharp.MaintainCache(request.DryRun.Value,HttpContext.RequestAborted));
    }
    [HttpPost("matches")]
    public async Task<IActionResult> Accept([FromBody] ExecutionRequest request) => StatusCode(202, manager.View(await manager.Accept(request, HttpContext.RequestAborted)));
    [HttpPost("candidates/matches")]
    public async Task<IActionResult> Candidate([FromBody] ExecutionRequest request)=>StatusCode(202,manager.View(await manager.Accept(request,HttpContext.RequestAborted,candidate:true)));
    [HttpGet("matches/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, [FromQuery] int? afterSequence = null)
    {
        var record = await manager.GetAsync(id, HttpContext.RequestAborted);
        if (afterSequence < -1) throw new ServiceFault(400, "Snapshot sequence is invalid.");
        if (afterSequence.HasValue) await record.WaitForSnapshot(afterSequence.Value, HttpContext.RequestAborted);
        if (record.Snapshot?["game"]?.Text("status") == "finished" && !record.Closed.Task.IsCompleted)
            await record.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10), HttpContext.RequestAborted);
        return Ok(manager.View(record));
    }
    [HttpPost("matches/{id:guid}/start")]
    public async Task<IActionResult> Start(Guid id, [FromBody] StartPayload request)
    {
        if (request.RequestId == Guid.Empty) throw new ServiceFault(400, "요청 ID가 필요합니다.");
        await manager.Start(await manager.GetAsync(id, HttpContext.RequestAborted)); return Ok(new { state = "running" });
    }
    [HttpPost("matches/{id:guid}/stop")]
    public async Task<IActionResult> Stop(Guid id, [FromBody] ExecutionStop request)
    {
        if (request.RequestId == Guid.Empty || !new[] { "user-stopped", "account-ended", "server-shutdown", "prepare-failed", "start-failed" }.Contains(request.Reason)) throw new ServiceFault(400, "종료 요청을 확인하세요.");
        if (request.Execution is { } execution)
        {
            if (execution.MatchId != id) throw new ServiceFault(400, "취소 대상 경기가 일치하지 않습니다.");
            await manager.Cancel(execution, request.Reason, HttpContext.RequestAborted);
        }
        else await manager.Stop(await manager.GetAsync(id, HttpContext.RequestAborted), request.Reason);
        return Ok(new { ok = true });
    }
    [HttpPost("validations")]
    public async Task<IActionResult> Validate([FromBody] ValidationRequest request) => Ok(await manager.Validate(request, HttpContext.RequestAborted));
    [HttpPost("results/{id:guid}/ack")]
    public async Task<IActionResult> Ack(Guid id, [FromBody] ResultAcknowledgement request) { await manager.Acknowledge(id, request); return Ok(new { ok = true }); }
    [HttpGet("matches/{id:guid}/events")]
    public async Task Events(Guid id)
    {
        var record = await manager.GetAsync(id, HttpContext.RequestAborted); Response.ContentType = "text/event-stream"; var previous = "";
        while (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            var value = manager.View(record).ToJsonString();
            if (value != previous)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted); deadline.CancelAfter(TimeSpan.FromSeconds(3));
                await Response.WriteAsync("event: execution\ndata: " + value + "\n\n", deadline.Token); await Response.Body.FlushAsync(deadline.Token); previous = value;
            }
            if (record.Closed.Task.IsCompleted) break;
            await Task.Delay(100, HttpContext.RequestAborted);
        }
    }
    [HttpGet("matches/{id:guid}/recording")]
    public async Task<IActionResult> Recording(Guid id)
    {
        var record = await manager.GetAsync(id, HttpContext.RequestAborted); if (!record.Closed.Task.IsCompleted) throw new ServiceFault(409, "실행 기록이 아직 완결되지 않았습니다.");
        var path = Path.Combine(settings.ExecutionRoot, "journals", id + ".jsonl");
        if (!System.IO.File.Exists(path)) path = Path.Combine(settings.ExecutionRoot, "journals", id + ".partial.jsonl");
        if (!System.IO.File.Exists(path)) throw new ServiceFault(404, "실행 기록이 없습니다.");
        return File(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous), "application/x-ndjson");
    }
}
