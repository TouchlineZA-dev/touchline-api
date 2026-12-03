using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Touchline.Api.Social.Services;
using Touchline.Api.Social.Users;

namespace Touchline.Api.Social.Controllers;

public sealed record ModReasonRequest(string? Reason);

public sealed record CreateReportRequest(string? TargetType, long TargetId, string? Reason, string? Note);

public sealed record ResolveReportRequest(string? Action, string? Reason);

/// <summary>Moderator routes. A moderator is an admin (app.users.is_admin) or a social.moderators row; everyone else gets 403 not_moderator.</summary>
[ApiController]
[Authorize]
[Route("api/v1/social/mod")]
public sealed class ModerationController(ModerationService moderation, SocialUserService users) : ControllerBase
{
    /// <summary>Hide a thread, post, room_message or room. Signed into the "mod" chain with the reason.</summary>
    [HttpPost("{targetType}/{id:long}/hide")]
    public async Task<ModResult> Hide(string targetType, long id, ModReasonRequest request, CancellationToken ct) =>
        await moderation.SetHiddenAsync((await users.RequireModeratorAsync(ct)).Id, targetType, id, true, request.Reason, ct);

    [HttpPost("{targetType}/{id:long}/unhide")]
    public async Task<ModResult> Unhide(string targetType, long id, ModReasonRequest request, CancellationToken ct) =>
        await moderation.SetHiddenAsync((await users.RequireModeratorAsync(ct)).Id, targetType, id, false, request.Reason, ct);

    /// <summary>The moderation log, newest first.</summary>
    [HttpGet("actions")]
    public async Task<Paged<ModActionView>> Actions([FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct)
    {
        await users.RequireModeratorAsync(ct);
        return await moderation.ActionsAsync(page, pageSize, ct);
    }

    /// <summary>The report queue (status: open, actioned, dismissed, all). reveal=true shows reporters, and logs that as a mod action.</summary>
    [HttpGet("reports")]
    public async Task<Paged<ReportView>> Reports([FromQuery] string? status, [FromQuery] bool reveal, [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct) =>
        await moderation.QueueAsync((await users.RequireModeratorAsync(ct)).Id, status, reveal, page, pageSize, ct);

    /// <summary>Resolve a report: action hide (hides the target) or dismiss.</summary>
    [HttpPost("reports/{id:long}/resolve")]
    public async Task<ReportView> Resolve(long id, ResolveReportRequest request, CancellationToken ct) =>
        await moderation.ResolveAsync((await users.RequireModeratorAsync(ct)).Id, id, request.Action, request.Reason, ct);
}

/// <summary>Reporting content (any signed-in fan).</summary>
[ApiController]
[Authorize]
[Route("api/v1/social/reports")]
public sealed class ReportsController(ModerationService moderation, SocialUserService users) : ControllerBase
{
    /// <summary>Report a thread, post, room_message or room. Who reported and the note are stored encrypted. 409 already_reported.</summary>
    [HttpPost]
    [EnableRateLimiting(SocialRateLimitPolicies.Reports)]
    public async Task<ActionResult<ReportReceipt>> Create(CreateReportRequest request, CancellationToken ct)
    {
        var receipt = await moderation.ReportAsync((await users.RequireAsync(ct)).Id, request.TargetType, request.TargetId, request.Reason, request.Note, ct);
        return StatusCode(StatusCodes.Status201Created, receipt);
    }
}
