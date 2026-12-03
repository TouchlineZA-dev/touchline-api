using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Touchline.Api.Social.Services;
using Touchline.Api.Social.Users;
using Touchline.Social.Core.Calls;

namespace Touchline.Api.Social.Controllers;

/// <param name="Params">The template's choices, e.g. {"pick": "home"} or {"line": "2.5", "pick": "over"} (numbers are accepted too).</param>
public sealed record CreateCallRequest([Required] int? FixtureId, [Required] string? Template, Dictionary<string, JsonElement>? Params,
    [Required] int? Confidence, string? Reasoning);

public sealed record CallVoteRequest([Required] string? Side);

/// <summary>Calls: predictions checked automatically against the final score.</summary>
[ApiController]
[Route("api/v1/social")]
public sealed class CallsController(CallService calls, SocialUserService users) : ControllerBase
{
    /// <summary>The four templates and their allowed values.</summary>
    [HttpGet("calls/templates")]
    public IReadOnlyList<CallTemplate> Templates() => CallTemplates.All;

    /// <summary>Make a Call before kickoff. 409 call_locked after kickoff, 409 call_exists for a second Call of the same kind.</summary>
    [HttpPost("calls")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.Calls)]
    public async Task<ActionResult<CallView>> Create(CreateCallRequest request, CancellationToken ct)
    {
        var me = await users.RequireAsync(ct);
        var parameters = (request.Params ?? []).ToDictionary(kv => kv.Key, kv => kv.Value.ValueKind switch
        {
            JsonValueKind.String => kv.Value.GetString() ?? "",
            JsonValueKind.Number => kv.Value.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => "",
        });
        var call = await calls.CreateAsync(me.Id, request.FixtureId!.Value, request.Template, parameters, request.Confidence!.Value, request.Reasoning, ct);
        return CreatedAtAction(nameof(Get), new { id = call.Id }, call);
    }

    /// <summary>A Call with its agree/disagree counts, my vote, its status and points once resolved.</summary>
    [HttpGet("calls/{id:long}")]
    public async Task<CallView> Get(long id, CancellationToken ct) => await calls.GetAsync(id, await users.ViewerAsync(ct), ct);

    /// <summary>Agree or disagree (once, before kickoff, not on your own Call).</summary>
    [HttpPut("calls/{id:long}/vote")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.Votes)]
    public async Task<CallView> Vote(long id, CallVoteRequest request, CancellationToken ct) =>
        await calls.VoteAsync(id, (await users.RequireAsync(ct)).Id, request.Side, ct);

    /// <summary>A fixture's Calls. sort: new (default) or contrarian.</summary>
    [HttpGet("fixtures/{fixtureId:int}/calls")]
    public async Task<Paged<CallView>> ForFixture(int fixtureId, [FromQuery] string? sort, [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct) =>
        await calls.ForFixtureAsync(fixtureId, sort, page, pageSize, await users.ViewerAsync(ct), ct);

    /// <summary>A fan's Calls. status: open, won, lost or void.</summary>
    [HttpGet("users/{userId:int}/calls")]
    public async Task<Paged<CallView>> ForUser(int userId, [FromQuery] string? status, [FromQuery] int? page, [FromQuery] int? pageSize, CancellationToken ct) =>
        await calls.ForUserAsync(userId, status, page, pageSize, await users.ViewerAsync(ct), ct);
}
