using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Touchline.Api.Social.Services;
using Touchline.Api.Social.Users;

namespace Touchline.Api.Social.Controllers;

/// <summary>The Call Score leaderboard and reputation.</summary>
[ApiController]
[Route("api/v1/social")]
public sealed class LeaderboardController(LeaderboardService leaderboard, SocialUserService users) : ControllerBase
{
    /// <summary>period: season (default) or week. clubId: fans of that club (503 schema_not_ready if the column isn't live).</summary>
    [HttpGet("leaderboard")]
    public Task<Paged<LeaderboardRow>> Get([FromQuery] string? period, [FromQuery] int? clubId, [FromQuery] int? page, [FromQuery] int? pageSize,
        CancellationToken ct) => leaderboard.LeaderboardAsync(period, clubId, page, pageSize, ct);

    [HttpGet("users/{userId:int}/reputation")]
    public Task<ReputationView> Reputation(int userId, CancellationToken ct) => leaderboard.ReputationAsync(userId, ct);

    [HttpGet("me/reputation")]
    [Authorize]
    public async Task<ReputationView> MyReputation(CancellationToken ct) => await leaderboard.ReputationAsync((await users.RequireAsync(ct)).Id, ct);
}

/// <summary>Moderator-only operations.</summary>
[ApiController]
[Authorize]
[Route("api/v1/social/admin")]
public sealed class AdminController(CallResolutionService resolution, VerificationService verification, SocialUserService users) : ControllerBase
{
    /// <summary>Runs one Call resolution pass now (the worker runs every Resolution:PollMinutes anyway).</summary>
    [HttpPost("resolve-now")]
    public async Task<ResolutionPass> ResolveNow(CancellationToken ct)
    {
        await users.RequireModeratorAsync(ct);
        return await resolution.RunPassAsync(ct);
    }

    /// <summary>Make a signed checkpoint now (the worker makes one daily at Checkpoint:Hour SAST).</summary>
    [HttpPost("checkpoints")]
    public async Task<ActionResult<CheckpointView>> Checkpoint(CancellationToken ct)
    {
        await users.RequireModeratorAsync(ct);
        return StatusCode(StatusCodes.Status201Created, await verification.CreateCheckpointAsync(ct));
    }
}
