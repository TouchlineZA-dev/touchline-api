using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Touchline.Api.Services;

namespace Touchline.Api.Controllers;

/// <summary>Anonymous placement delivery and privacy-minimal ad engagement events.</summary>
[ApiController]
[Route("api/v1/ads")]
public sealed class AdsController(AdService ads) : TouchlineControllerBase
{
    /// <summary>Returns an eligible soccer-product creative, or 204 when the placement has no ad.</summary>
    [HttpGet("{placement}")]
    [EnableRateLimiting(RateLimitPolicies.Anonymous)]
    public async Task<IActionResult> Get(string placement, CancellationToken ct)
    {
        var ad = await ads.DeliverAsync(placement, ct);
        return ad is null ? NoContent() : Ok(ad);
    }

    /// <summary>Record only after the client confirms the ad met its display visibility rule. Event ID is idempotent.</summary>
    [HttpPost("{placement}/impressions")]
    [EnableRateLimiting(RateLimitPolicies.Anonymous)]
    public async Task<IActionResult> Impression(string placement, AdEventRequest request, CancellationToken ct) =>
        Ok(await ads.RecordImpressionAsync(placement, request, ct));

    /// <summary>Record a click tied to an already recorded impression event.</summary>
    [HttpPost("{placement}/clicks")]
    [EnableRateLimiting(RateLimitPolicies.Anonymous)]
    public async Task<IActionResult> Click(string placement, AdEventRequest request, CancellationToken ct) =>
        Ok(await ads.RecordClickAsync(placement, request, ct));
}
