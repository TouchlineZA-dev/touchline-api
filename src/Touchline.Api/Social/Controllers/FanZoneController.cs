using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Touchline.Api.Social.Services;
using Touchline.Api.Social.Services.Insight;
using Touchline.Api.Social.Users;

namespace Touchline.Api.Social.Controllers;

public sealed record RenameRoomRequest(string? Name);

public sealed record RepliesSeenRequest(long? UpToPostId);

public sealed record RepliesSeenResponse(int UnseenCount);

public sealed record PickRequest(string? Pick);

/// <summary>
/// Fan Zone user basics (migration 022): removing your own words, managing your private rooms, blocking, your activity.
/// Every route answers 503 schema_not_ready until 022 is live.
/// </summary>
[ApiController]
[Route("api/v1/social")]
public sealed class FanZoneController(PostService posts, RoomService rooms, BlockService blocks, CallService calls, SocialUserService users) : ControllerBase
{
    // ---- Removing your own posts and messages ----------------------------------------------------------------------

    /// <summary>Remove your own take. Readers see "Removed by the author"; the signed record stays. 409 not_removable for a Call.</summary>
    [HttpDelete("posts/{id:long}")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.Votes)]
    public async Task<PostView> RemovePost(long id, CancellationToken ct) => await posts.RemoveAsync(id, (await users.RequireAsync(ct)).Id, ct);

    /// <summary>Remove your own room message ("message_removed" goes to the room, without the text).</summary>
    [HttpDelete("rooms/{roomId:long}/messages/{id:long}")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.Votes)]
    public async Task<MessageView> RemoveMessage(long roomId, long id, CancellationToken ct) =>
        await rooms.RemoveMessageAsync(roomId, id, (await users.RequireAsync(ct)).Id, ct);

    // ---- Private rooms -------------------------------------------------------------------------------------------

    /// <summary>Rename your private room (owner only; the name is filtered like any text).</summary>
    [HttpPatch("rooms/{id:long}")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.RoomWrites)]
    public async Task<RoomView> Rename(long id, RenameRoomRequest request, CancellationToken ct) =>
        await rooms.RenameAsync(id, (await users.RequireAsync(ct)).Id, request.Name, ct);

    /// <summary>Replace your private room's invite code (owner only). The old code stops working.</summary>
    [HttpPost("rooms/{id:long}/invite-code")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.RoomWrites)]
    public async Task<RoomView> ResetInviteCode(long id, CancellationToken ct) => await rooms.ResetInviteCodeAsync(id, (await users.RequireAsync(ct)).Id, ct);

    /// <summary>Close your private room for good (owner only): read-only from then on.</summary>
    [HttpPost("rooms/{id:long}/close")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.RoomWrites)]
    public async Task<RoomView> Close(long id, CancellationToken ct) => await rooms.CloseAsync(id, (await users.RequireAsync(ct)).Id, ct);

    /// <summary>Leave a private room (members; the owner closes it instead). Rejoin with the invite code.</summary>
    [HttpPost("rooms/{id:long}/leave")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.RoomWrites)]
    public async Task<IActionResult> Leave(long id, CancellationToken ct)
    {
        await rooms.LeaveAsync(id, (await users.RequireAsync(ct)).Id, ct);
        return NoContent();
    }

    /// <summary>A private room's members (members only).</summary>
    [HttpGet("rooms/{id:long}/members")]
    [Authorize]
    public async Task<IReadOnlyList<RoomMemberView>> Members(long id, CancellationToken ct) => await rooms.MembersAsync(id, await users.ViewerAsync(ct), ct);

    // ---- Blocking ------------------------------------------------------------------------------------------------

    /// <summary>Block a fan. Private: they aren't told, and only you see the flag on their content.</summary>
    [HttpPut("blocks/{userId:int}")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.RoomWrites)]
    public async Task<BlockedFanView> Block(int userId, CancellationToken ct) => await blocks.BlockAsync((await users.RequireAsync(ct)).Id, userId, ct);

    [HttpDelete("blocks/{userId:int}")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.RoomWrites)]
    public async Task<IActionResult> Unblock(int userId, CancellationToken ct)
    {
        await blocks.UnblockAsync((await users.RequireAsync(ct)).Id, userId, ct);
        return NoContent();
    }

    /// <summary>The fans you've blocked.</summary>
    [HttpGet("blocks")]
    [Authorize]
    public async Task<IReadOnlyList<BlockedFanView>> Blocked(CancellationToken ct) => await blocks.ListAsync((await users.RequireAsync(ct)).Id, ct);

    // ---- My activity ---------------------------------------------------------------------------------------------

    /// <summary>Posts I wrote, newest first.</summary>
    [HttpGet("me/posts")]
    [Authorize]
    public async Task<Paged<PostView>> MyPosts([FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct) =>
        await posts.AuthoredByAsync((await users.RequireAsync(ct)).Id, page, pageSize, ct);

    /// <summary>Replies to my posts, newest first, with how many I haven't seen.</summary>
    [HttpGet("me/replies")]
    [Authorize]
    public async Task<RepliesToMe> MyReplies([FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct) =>
        await posts.RepliesToAsync((await users.RequireAsync(ct)).Id, page, pageSize, ct);

    /// <summary>Mark replies as seen (up to a reply id, or all of them).</summary>
    [HttpPost("me/replies/seen")]
    [Authorize]
    public async Task<RepliesSeenResponse> RepliesSeen(RepliesSeenRequest? request, CancellationToken ct) =>
        new(await posts.MarkRepliesSeenAsync((await users.RequireAsync(ct)).Id, request?.UpToPostId, ct));

    /// <summary>My Calls. status: open, won, lost or void.</summary>
    [HttpGet("me/calls")]
    [Authorize]
    public async Task<Paged<CallView>> MyCalls([FromQuery] string? status, [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct)
    {
        var me = await users.RequireAsync(ct);
        return await calls.ForUserAsync(me.Id, status, page, pageSize, new Viewer(me.Id, me.IsModerator), ct);
    }

    /// <summary>The private rooms I'm in.</summary>
    [HttpGet("me/rooms")]
    [Authorize]
    public async Task<IReadOnlyList<RoomView>> MyRooms(CancellationToken ct) => await rooms.MyRoomsAsync((await users.RequireAsync(ct)).Id, ct);
}

/// <summary>Match Insight (migration 022): fans' win picks, top predictors, head to head, form and buzz: football stats and fan opinion.</summary>
[ApiController]
[Route("api/v1/social")]
public sealed class InsightController(InsightService insight, SocialUserService users) : ControllerBase
{
    /// <summary>Pick who wins (home, draw or away). Changeable until kickoff; the latest counts. Allowed while muted.</summary>
    [HttpPut("fixtures/{fixtureId:int}/pick")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.Picks)]
    public async Task<PickResult> Pick(int fixtureId, PickRequest request, CancellationToken ct) =>
        await insight.PickAsync(fixtureId, (await users.RequireAsync(ct)).Id, request.Pick, ct);

    /// <summary>The match's insight. Public; with a token it includes myPick (and the split once you've picked).</summary>
    [HttpGet("fixtures/{fixtureId:int}/insight")]
    public async Task<InsightView> Get(int fixtureId, CancellationToken ct) => await insight.GetAsync(fixtureId, await users.ViewerAsync(ct), ct);

    /// <summary>How accurate each prediction source has been (hit rate, Brier score, calibration). Void matches are left out.</summary>
    [HttpGet("insight/track-record")]
    public async Task<TrackRecordView> TrackRecord([FromQuery] int? season, [FromQuery] int? competitionId, CancellationToken ct) =>
        await insight.TrackRecordAsync(season, competitionId, ct);
}
