using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Services;
using Touchline.Api.Social.Services.Insight;
using Touchline.Api.Social.Users;

namespace Touchline.Api.Social.Controllers;

public sealed record SwitchRequest(string? Pick, string? Reason);

public sealed record AwardVoteRequest(long? PlayerId);

/// <summary>
/// The half-time switch, Touchline Man of the Match / Man of the Weekend and the match stats panel (migration 023).
/// Football stats and fan opinion only.
/// </summary>
[ApiController]
[Route("api/v1/social")]
public sealed class HalftimeAwardsController(HalftimeService halftime, InsightService insight, AwardsService awards, MatchStatsService stats,
    SocialUserService users, SchemaInfo schema) : ControllerBase
{
    /// <summary>Switch your pre-match pick once at half-time, with a reason (10–280 characters). Posts "Switched X → Y: reason" in the match thread.</summary>
    [HttpPut("fixtures/{fixtureId:int}/pick/halftime")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.Posts)]
    public async Task<SwitchResult> Switch(int fixtureId, SwitchRequest request, CancellationToken ct)
    {
        var me = await users.RequireAsync(ct);
        var (from, to, postId) = await halftime.SwitchAsync(fixtureId, me.Id, request.Pick, request.Reason, ct);
        return new SwitchResult(fixtureId, from, to, postId, await insight.GetAsync(fixtureId, Viewer.Of(me.Id), ct));
    }

    /// <summary>Man of the Match: the players who played, grouped by team, with their stat line. Results after you vote or after voting closes.</summary>
    [HttpGet("fixtures/{fixtureId:int}/motm")]
    public async Task<MotmView> Motm(int fixtureId, CancellationToken ct) => await awards.MotmAsync(fixtureId, await users.ViewerAsync(ct), ct);

    /// <summary>Vote for Man of the Match (changeable until voting closes; the latest counts).</summary>
    [HttpPut("fixtures/{fixtureId:int}/motm")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.Picks)]
    public async Task<MotmView> VoteMotm(int fixtureId, AwardVoteRequest request, CancellationToken ct)
    {
        var me = await users.RequireAsync(ct);
        if (request.PlayerId is not { } playerId) throw ApiProblem.BadRequest("invalid_request", "playerId is required.");
        return await awards.VoteMotmAsync(fixtureId, me.Id, playerId, ct);
    }

    /// <summary>Man of the Weekend for a gameweek: the round's Man of the Match winners.</summary>
    [HttpGet("gameweeks/{gameweekId:int}/motw")]
    public async Task<MotwView> Motw(int gameweekId, CancellationToken ct)
    {
        await RequireGameweeksAsync(ct);
        return await awards.MotwAsync(gameweekId, await users.ViewerAsync(ct), ct);
    }

    [HttpPut("gameweeks/{gameweekId:int}/motw")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.Picks)]
    public async Task<MotwView> VoteMotw(int gameweekId, AwardVoteRequest request, CancellationToken ct)
    {
        await RequireGameweeksAsync(ct);
        var me = await users.RequireAsync(ct);
        if (request.PlayerId is not { } playerId) throw ApiProblem.BadRequest("invalid_request", "playerId is required.");
        return await awards.VoteMotwAsync(gameweekId, me.Id, playerId, ct);
    }

    /// <summary>The hall of fame: every Man of the Match and Man of the Weekend winner, and the count per player.</summary>
    [HttpGet("awards")]
    public async Task<HallOfFameView> Awards([FromQuery] int? season, CancellationToken ct) => await awards.HallOfFameAsync(season, ct);

    /// <summary>Football stats for both teams over their last N finished matches (default 10, at most 20), plus head to head.</summary>
    [HttpGet("fixtures/{fixtureId:int}/stats")]
    public async Task<MatchStatsView> Stats(int fixtureId, [FromQuery] int? last, CancellationToken ct)
    {
        if (!await schema.HalftimeAwardsAsync(ct)) throw HalftimeService.SchemaNotReady();
        return await stats.GetAsync(fixtureId, last, ct);
    }

    private async Task RequireGameweeksAsync(CancellationToken ct)
    {
        if (!await schema.GameweeksAsync(ct))
            throw ApiProblem.Unavailable("schema_not_ready", "Man of the Weekend needs the gameweek tables (app.gameweeks, app.fixture_gameweek_assignments).");
    }
}
