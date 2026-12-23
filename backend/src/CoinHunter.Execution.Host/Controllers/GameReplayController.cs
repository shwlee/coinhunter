using CoinHunter.Execution.Host.Services;
using Microsoft.AspNetCore.Mvc;

namespace CoinHunter.Execution.Host.Controllers;

[ApiController]
[Route("internal/v1/game-records")]
public sealed class GameReplayController(GameReplayReader replay) : ControllerBase
{
    [HttpGet("{id:guid}/replay")]
    public async Task<IActionResult> Replay(Guid id, [FromQuery] int version, [FromQuery] int? offset = null, [FromQuery] double? atMs = null) =>
        Ok(await replay.Read(id, version, offset, atMs, HttpContext.RequestAborted));
}
