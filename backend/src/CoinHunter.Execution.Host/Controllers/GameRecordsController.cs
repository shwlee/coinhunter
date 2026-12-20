using CoinHunter.Execution.Host.Services;
using CoinHunter.Infrastructure.Storage;
using Microsoft.AspNetCore.Mvc;

namespace CoinHunter.Execution.Host.Controllers;

// Service authentication is applied to /internal/v1 by BackendFoundation.
// Operations/browser routes must never proxy these private records directly.
[ApiController]
[Route("internal/v1/game-records")]
public sealed class GameRecordsController(IGameRecordStore store, GameRecordIngestion ingestion) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? state, [FromQuery] int offset = 0, [FromQuery] int limit = 100)
    {
        var records = await store.ListAsync(state, offset, limit, HttpContext.RequestAborted);
        return Ok(new { records = records.Select(record => new { record, ingestion = ingestion.Status(record.ExecutionId) }) });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id) =>
        Ok(new { record = await Require(id), ingestion = ingestion.Status(id) });

    [HttpGet("{id:guid}/calls")]
    public async Task<IActionResult> Calls(Guid id, [FromQuery] int playerId, [FromQuery] long afterCall = 0,
        [FromQuery] long? callId = null, [FromQuery] int limit = 100)
    {
        await Require(id);
        if (callId.HasValue)
        {
            if (callId < 1) throw new ServiceFault(400, "호출 ID를 확인하세요.");
            var calls = await store.CallsAsync(id, playerId, callId.Value - 1, 1, HttpContext.RequestAborted);
            return calls.SingleOrDefault()?.CallId == callId ? Ok(calls[0]) : NotFound();
        }
        return Ok(await store.CallsAsync(id, playerId, afterCall, limit, HttpContext.RequestAborted));
    }

    [HttpGet("{id:guid}/turns")]
    public async Task<IActionResult> Turns(Guid id, [FromQuery] int playerId, [FromQuery] int afterTurn = 0, [FromQuery] int limit = 100)
    {
        await Require(id);
        return Ok(await store.TurnsAsync(id, playerId, afterTurn, limit, HttpContext.RequestAborted));
    }

    [HttpGet("{id:guid}/results")]
    public async Task<IActionResult> Result(Guid id, [FromQuery] int version = 1)
    {
        if (version < 1) throw new ServiceFault(400, "결과 버전을 확인하세요.");
        var result = await store.ResultAsync(id, version, HttpContext.RequestAborted);
        return result is null ? NotFound() : Ok(result);
    }

    [HttpGet("notifications")]
    public async Task<IActionResult> Notifications([FromQuery] int limit = 100) =>
        Ok(await store.PendingNotificationsAsync(limit, HttpContext.RequestAborted));

    [HttpPost("notifications/ack")]
    public async Task<IActionResult> Ack([FromBody] GameResultNotification notification)
    {
        await store.AcknowledgeNotificationAsync(notification, HttpContext.RequestAborted);
        return Ok(new { ok = true });
    }

    private async Task<GameRecordHeader> Require(Guid id) =>
        await store.GetAsync(id, HttpContext.RequestAborted) ??
        throw new ServiceFault(404, "게임 DB에서 실행 기록을 찾을 수 없습니다.");
}
