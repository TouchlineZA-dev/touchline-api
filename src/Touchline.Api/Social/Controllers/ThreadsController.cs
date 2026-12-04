using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Touchline.Api.Social.Services;
using Touchline.Api.Social.Users;

namespace Touchline.Api.Social.Controllers;

public sealed record CreateThreadRequest(string? Title, string? Body);

public sealed record CreatedThreadResponse(ThreadView Thread, PostView FirstPost);

/// <summary>Threads. Reads are public; writes need a token and an app.users profile.</summary>
[ApiController]
[Route("api/v1/social")]
public sealed class ThreadsController(ThreadService threads, PostService posts, SocialUserService users) : ControllerBase
{
    /// <summary>Threads with the newest activity first. kind: match, team, player or open. q: search titles (2+ characters).</summary>
    [HttpGet("threads")]
    public async Task<Paged<ThreadView>> List([FromQuery] string? kind, [FromQuery] int? teamId, [FromQuery] int? playerId,
        [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct, [FromQuery] string? q = null) =>
        await threads.ListAsync(kind, teamId, playerId, page, pageSize, await users.ViewerAsync(ct), ct, q);

    /// <summary>The match thread ("Home v Away"), opened by the first signed-in visit. 404 fixture_not_found, or thread_not_found before that.</summary>
    [HttpGet("fixtures/{fixtureId:int}/thread")]
    public async Task<ThreadView> FixtureThread(int fixtureId, CancellationToken ct) => await threads.GetOrCreateSystemAsync(ThreadService.Match, fixtureId, await users.ViewerAsync(ct), ct);

    /// <summary>The team's thread, created on first use. 404 team_not_found.</summary>
    [HttpGet("teams/{teamId:int}/thread")]
    public async Task<ThreadView> TeamThread(int teamId, CancellationToken ct) => await threads.GetOrCreateSystemAsync(ThreadService.Team, teamId, await users.ViewerAsync(ct), ct);

    /// <summary>The player's thread, created on first use. 404 player_not_found.</summary>
    [HttpGet("players/{playerId:int}/thread")]
    public async Task<ThreadView> PlayerThread(int playerId, CancellationToken ct) => await threads.GetOrCreateSystemAsync(ThreadService.Player, playerId, await users.ViewerAsync(ct), ct);

    /// <summary>Start an open thread with its first post.</summary>
    [HttpPost("threads")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.Threads)]
    public async Task<ActionResult<CreatedThreadResponse>> Create(CreateThreadRequest request, CancellationToken ct)
    {
        var me = await users.RequireAsync(ct);
        var (thread, first) = await threads.CreateOpenAsync(me.Id, request.Title, request.Body, ct);
        return CreatedAtAction(nameof(Get), new { id = thread.Id }, new CreatedThreadResponse(thread, first));
    }

    [HttpGet("threads/{id:long}")]
    public async Task<ThreadView> Get(long id, CancellationToken ct) => await threads.GetAsync(id, await users.ViewerAsync(ct), ct);

    /// <summary>Top-level posts with their replyCount. sort: new (default) or top.</summary>
    [HttpGet("threads/{id:long}/posts")]
    public async Task<Paged<PostView>> Posts(long id, [FromQuery] string? sort, [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct) =>
        await posts.ListAsync(id, sort, page, pageSize, await users.ViewerAsync(ct), ct);
}
