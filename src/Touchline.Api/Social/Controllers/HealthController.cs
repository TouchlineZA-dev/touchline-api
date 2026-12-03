using Microsoft.AspNetCore.Mvc;
using Touchline.Api.Social.Services;

namespace Touchline.Api.Social.Controllers;

[ApiController]
[Route("api/v1/social/health")]
public sealed class HealthController(HealthService health) : ControllerBase
{
    /// <summary>200 whenever the process is up. No database call: the Railway health check.</summary>
    [HttpGet("live")]
    public IActionResult Live() => Ok(new { status = "ok" });

    /// <summary>200 ok, or 503 unavailable when the database can't be reached; plus each worker's state.</summary>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var (ok, body) = await health.CheckAsync(ct);
        return StatusCode(ok ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable, body);
    }
}
