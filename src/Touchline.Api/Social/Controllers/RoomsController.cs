using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Touchline.Api.Social.Services;
using Touchline.Api.Social.Users;

namespace Touchline.Api.Social.Controllers;

public sealed record CreateRoomRequest(string? Name);

public sealed record JoinRoomRequest(string? Code);

public sealed record SendMessageRequest(string? Body);

/// <summary>Live match rooms (REST). Real-time use goes through the hub at /hubs/live; see docs/live-rooms.md.</summary>
[ApiController]
[Route("api/v1/social")]
public sealed class RoomsController(RoomService rooms, SocialUserService users) : ControllerBase
{
    /// <summary>The fixture's public room (created on first use) and, when signed in, my private rooms for it.</summary>
    [HttpGet("fixtures/{fixtureId:int}/rooms")]
    public async Task<IReadOnlyList<RoomView>> List(int fixtureId, CancellationToken ct) =>
        await rooms.ListForFixtureAsync(fixtureId, await users.ViewerAsync(ct), ct);

    /// <summary>Create a private watch-party room with an invite code.</summary>
    [HttpPost("fixtures/{fixtureId:int}/rooms")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.RoomWrites)]
    public async Task<ActionResult<RoomView>> Create(int fixtureId, CreateRoomRequest request, CancellationToken ct)
    {
        var room = await rooms.CreatePrivateAsync(fixtureId, (await users.RequireAsync(ct)).Id, request.Name, ct);
        return CreatedAtAction(nameof(Get), new { id = room.Id }, room);
    }

    /// <summary>Join a private room with its invite code.</summary>
    [HttpPost("rooms/join")]
    [Authorize]
    [EnableRateLimiting(SocialRateLimitPolicies.RoomWrites)]
    public async Task<RoomView> Join(JoinRoomRequest request, CancellationToken ct) =>
        await rooms.JoinAsync((await users.RequireAsync(ct)).Id, request.Code, ct);

    [HttpGet("rooms/{id:long}")]
    public async Task<RoomView> Get(long id, CancellationToken ct) => await rooms.GetAsync(id, await users.ViewerAsync(ct), ct);

    /// <summary>History, newest first. Page back with ?before={oldest id you have}.</summary>
    [HttpGet("rooms/{id:long}/messages")]
    public async Task<IReadOnlyList<MessageView>> Messages(long id, [FromQuery] long? before, CancellationToken ct) =>
        await rooms.MessagesAsync(id, await users.ViewerAsync(ct), before, ct);

    /// <summary>Send a message without WebSockets (same rules as the hub's SendMessage).</summary>
    [HttpPost("rooms/{id:long}/messages")]
    [Authorize]
    public async Task<ActionResult<MessageView>> Send(long id, SendMessageRequest request, CancellationToken ct)
    {
        var message = await rooms.SendAsync(id, (await users.RequireAsync(ct)).Id, request.Body, ct);
        return StatusCode(StatusCodes.Status201Created, message);
    }

    /// <summary>The match feed so far, oldest first.</summary>
    [HttpGet("rooms/{id:long}/feed")]
    public async Task<IReadOnlyList<FeedItemView>> Feed(long id, CancellationToken ct) =>
        await rooms.FeedAsync(id, await users.ViewerAsync(ct), ct);
}
