using Microsoft.AspNetCore.Mvc;
using Touchline.Api.Models;
using Touchline.Api.Services;
using Touchline.Api.Users;

namespace Touchline.Api.Controllers;

/// <summary>Internal administration API for the separate Touchline advertising portal.</summary>
[Route("api/v1/admin/ads")]
[ServiceFilter(typeof(AdminAuditFilter))]
public sealed class AdminAdsController(CurrentUser currentUser, UserService users, AdminService admin, AdService ads)
    : FantasyControllerBase(currentUser, users)
{
    [HttpGet("advertisers")]
    public async Task<IActionResult> Advertisers(CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await ads.AdvertisersAsync(ct));
    }

    [HttpGet("placements")]
    public async Task<IActionResult> Placements(CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await ads.PlacementsAsync(ct));
    }

    [HttpPost("advertisers")]
    public async Task<IActionResult> CreateAdvertiser(CreateAdvertiserRequest request, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        var advertiser = await ads.CreateAdvertiserAsync(request, ct);
        return StatusCode(StatusCodes.Status201Created, advertiser);
    }

    [HttpPost("advertisers/{id:long}/deactivate")]
    public async Task<IActionResult> DeactivateAdvertiser(long id, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        await ads.DeactivateAdvertiserAsync(id, ct);
        return NoContent();
    }

    [HttpGet("campaigns")]
    public async Task<IActionResult> Campaigns(CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await ads.CampaignsAsync(ct));
    }

    [HttpPost("campaigns")]
    public async Task<IActionResult> CreateCampaign(CreateAdCampaignRequest request, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return StatusCode(StatusCodes.Status201Created, await ads.CreateCampaignAsync(request, ct));
    }

    [HttpPut("campaigns/{id:long}")]
    public async Task<IActionResult> UpdateCampaign(long id, CreateAdCampaignRequest request, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await ads.UpdateCampaignAsync(id, request, ct));
    }

    [HttpGet("campaigns/{id:long}/creatives")]
    public async Task<IActionResult> Creatives(long id, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await ads.CreativesAsync(id, ct));
    }

    [HttpPost("campaigns/{id:long}/creatives")]
    public async Task<IActionResult> CreateCreative(long id, CreateAdCreativeRequest request, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return StatusCode(StatusCodes.Status201Created, await ads.CreateCreativeAsync(id, request, ct));
    }

    [HttpPost("creatives/{id:long}/deactivate")]
    public async Task<IActionResult> DeactivateCreative(long id, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        await ads.DeactivateCreativeAsync(id, ct);
        return NoContent();
    }

    [HttpPost("campaigns/{id:long}/approve")]
    public async Task<IActionResult> Approve(long id, ReviewAdCampaignRequest request, CancellationToken ct)
    {
        var me = await RequireAdminAsync(ct);
        return Ok(await ads.ReviewAsync(id, me.Id, "approved", request.Reason, ct));
    }

    [HttpPost("campaigns/{id:long}/reject")]
    public async Task<IActionResult> Reject(long id, ReviewAdCampaignRequest request, CancellationToken ct)
    {
        var me = await RequireAdminAsync(ct);
        return Ok(await ads.ReviewAsync(id, me.Id, "rejected", request.Reason, ct));
    }

    [HttpPost("campaigns/{id:long}/pause")]
    public async Task<IActionResult> Pause(long id, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await ads.SetCampaignStateAsync(id, "paused", ct));
    }

    [HttpPost("campaigns/{id:long}/resume")]
    public async Task<IActionResult> Resume(long id, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await ads.SetCampaignStateAsync(id, "approved", ct));
    }

    [HttpPost("campaigns/{id:long}/complete")]
    public async Task<IActionResult> Complete(long id, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await ads.SetCampaignStateAsync(id, "completed", ct));
    }

    [HttpGet("reports")]
    public async Task<IActionResult> Reports([FromQuery] long? campaignId, CancellationToken ct)
    {
        await RequireAdminAsync(ct);
        return Ok(await ads.ReportsAsync(campaignId, ct));
    }

    private async Task<AppUser> RequireAdminAsync(CancellationToken ct)
    {
        var me = await MeAsync(ct);
        await admin.RequireAdminAsync(me.Id, ct);
        return me;
    }
}
