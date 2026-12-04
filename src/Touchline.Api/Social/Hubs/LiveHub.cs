using System.Collections.Concurrent;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Services;
using Touchline.Api.Social.Users;

namespace Touchline.Api.Social.Hubs;

/// <summary>
/// The live room hub at /hubs/live (docs/live-rooms.md). The token is checked when the connection opens (sent as
/// access_token in the query string for WebSockets), and the connection is closed when the token expires
/// (CloseOnAuthenticationExpiration, review L1). Every method looks the caller up again from the token's sub, so the
/// sender is always the signed-in user, and <see cref="HubSessionMonitor"/> closes connections of accounts that have
/// since been suspended or deleted. Errors come back as HubException messages "code: explanation".
/// </summary>
[Authorize]
public sealed class LiveHub(RoomService rooms, SocialUserService users, HubConnections connections) : Hub
{
    public static string Group(long roomId) => $"room:{roomId}";

    public override Task OnConnectedAsync()
    {
        if (Guid.TryParse(Context.User?.FindFirst("sub")?.Value, out var sub)) connections.Add(Context, sub);
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        connections.Remove(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>Checks access, subscribes this connection to the room, and returns the room, recent messages and feed.</summary>
    public Task<JoinRoomResult> JoinRoom(long roomId) => Guard(async me =>
    {
        var result = await rooms.JoinViewAsync(roomId, new Viewer(me.Id, me.IsModerator), Context.ConnectionAborted);
        await Groups.AddToGroupAsync(Context.ConnectionId, Group(roomId), Context.ConnectionAborted);
        connections.Joined(Context.ConnectionId, roomId);
        return result;
    });

    /// <summary>Sends a signed message; everyone in the room (the sender included) gets it as "message".</summary>
    public Task<MessageView> SendMessage(long roomId, string body) => Guard(me => rooms.SendAsync(roomId, me.Id, body, Context.ConnectionAborted));

    /// <summary>An ephemeral reaction (RoomRules.Reactions), broadcast as "reaction"; not stored.</summary>
    public Task React(long roomId, string key) => Guard(async me =>
    {
        await rooms.ReactAsync(roomId, me.Id, key, Context.ConnectionAborted);
        return true;
    });

    public async Task LeaveRoom(long roomId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, Group(roomId));
        connections.Left(Context.ConnectionId, roomId);
    }

    private async Task<T> Guard<T>(Func<SocialUser, Task<T>> work)
    {
        try
        {
            var sub = Guid.TryParse(Context.User?.FindFirst("sub")?.Value, out var id) ? id : throw new HubException("token_invalid: The token has no user id.");
            var me = await users.FindAsync(sub, Context.ConnectionAborted);
            return await work(me);
        }
        catch (ModerationProblem problem)
        {
            // Language, link and mute refusals: the same JSON body as REST ({ code, title, message, strike, mutedUntil }).
            throw new HubException(problem.ToJson());
        }
        catch (ApiProblem problem)
        {
            throw new HubException($"{problem.Code}: {problem.Detail ?? problem.Title}");
        }
    }
}

/// <summary>
/// The hub connections on this instance: who they belong to and which rooms they joined, so a hidden room can be
/// emptied (SignalR can't list a group's members) and connections of suspended accounts can be closed.
/// </summary>
public sealed class HubConnections
{
    private sealed record Entry(HubCallerContext Context, Guid Sub, ConcurrentDictionary<long, byte> Rooms);

    private readonly ConcurrentDictionary<string, Entry> _entries = new();

    public void Add(HubCallerContext context, Guid sub) => _entries[context.ConnectionId] = new Entry(context, sub, new());

    public void Remove(string connectionId) => _entries.TryRemove(connectionId, out _);

    public void Joined(string connectionId, long roomId)
    {
        if (_entries.TryGetValue(connectionId, out var e)) e.Rooms[roomId] = 0;
    }

    public void Left(string connectionId, long roomId)
    {
        if (_entries.TryGetValue(connectionId, out var e)) e.Rooms.TryRemove(roomId, out _);
    }

    public IReadOnlyList<string> InRoom(long roomId) => _entries.Where(e => e.Value.Rooms.ContainsKey(roomId)).Select(e => e.Key).ToList();

    /// <summary>The connections in a room with the Supabase user behind each (for per-user delivery, e.g. blocks).</summary>
    public IReadOnlyList<(string ConnectionId, Guid Sub)> InRoomWithUsers(long roomId) =>
        _entries.Where(e => e.Value.Rooms.ContainsKey(roomId)).Select(e => (e.Key, e.Value.Sub)).ToList();

    public IReadOnlyCollection<Guid> Users() => _entries.Values.Select(e => e.Sub).Distinct().ToList();

    /// <summary>Closes every connection of this Supabase user.</summary>
    public int Abort(Guid sub)
    {
        var closed = 0;
        foreach (var (id, e) in _entries.Where(e => e.Value.Sub == sub).ToList())
        {
            e.Context.Abort();
            _entries.TryRemove(id, out _);
            closed++;
        }
        return closed;
    }

    public int Count => _entries.Count;
}

/// <summary>Sends hub events from anywhere (REST fallback, the feed pump, moderation).</summary>
public sealed class HubBroadcaster(IHubContext<LiveHub> hub, HubConnections connections, Db db, SchemaInfo schema) : LiveBroadcaster
{
    /// <summary>
    /// A new message to the room. Fans who have blocked its author (022) get it flagged blockedAuthor, so their app collapses
    /// it ("Hidden: you blocked this fan"); everyone else gets it as is.
    /// </summary>
    public override async Task MessageAsync(MessageView message, CancellationToken ct)
    {
        var group = LiveHub.Group(message.RoomId);
        var inRoom = connections.InRoomWithUsers(message.RoomId);
        if (message.Author is null || inRoom.Count == 0 || !await schema.FanZoneAsync(ct))
        {
            await hub.Clients.Group(group).SendAsync("message", message, ct);
            return;
        }
        var subs = inRoom.Select(c => c.Sub).Distinct().ToArray();
        var blockers = (await db.QueryAsync("""
            SELECT u.auth_user_id FROM social.blocks_current b JOIN app.users u ON u.id = b.blocker_id
            WHERE b.blocked_id = @author AND u.auth_user_id = ANY(@subs)
            """, new { author = message.Author.UserId, subs }, r => r.GetGuid(0), ct)).ToHashSet();
        var blockerConnections = inRoom.Where(c => blockers.Contains(c.Sub)).Select(c => c.ConnectionId).ToList();
        if (blockerConnections.Count == 0)
        {
            await hub.Clients.Group(group).SendAsync("message", message, ct);
            return;
        }
        await hub.Clients.GroupExcept(group, blockerConnections).SendAsync("message", message, ct);
        await hub.Clients.Clients(blockerConnections).SendAsync("message", message with { BlockedAuthor = true }, ct);
    }

    public override Task MessageRemovedAsync(MessageRemovedEvent removed, CancellationToken ct) =>
        hub.Clients.Group(LiveHub.Group(removed.RoomId)).SendAsync("message_removed", removed, ct);

    public override Task RoomUpdatedAsync(RoomUpdatedEvent updated, CancellationToken ct) =>
        hub.Clients.Group(LiveHub.Group(updated.RoomId)).SendAsync("room_updated", updated, ct);

    public override Task ReactionAsync(ReactionEvent reaction, CancellationToken ct) =>
        hub.Clients.Group(LiveHub.Group(reaction.RoomId)).SendAsync("reaction", reaction, ct);

    public override Task FeedAsync(FeedEvent feed, CancellationToken ct) =>
        hub.Clients.Group(LiveHub.Group(feed.RoomId)).SendAsync("feed", feed, ct);

    public override Task MessageHiddenAsync(MessageHiddenEvent hidden, CancellationToken ct) =>
        hub.Clients.Group(LiveHub.Group(hidden.RoomId)).SendAsync("message_hidden", hidden, ct);

    public override async Task RoomHiddenAsync(RoomHiddenEvent hidden, CancellationToken ct)
    {
        var group = LiveHub.Group(hidden.RoomId);
        await hub.Clients.Group(group).SendAsync("room_hidden", hidden, ct);
        foreach (var connectionId in connections.InRoom(hidden.RoomId))
        {
            await hub.Groups.RemoveFromGroupAsync(connectionId, group, ct);
            connections.Left(connectionId, hidden.RoomId);
        }
    }
}

/// <summary>The "HubSessions" section.</summary>
public sealed class HubSessionOptions
{
    public const string SectionName = "Social:HubSessions";

    public bool Enabled { get; set; } = true;

    /// <summary>How often connected accounts are re-checked.</summary>
    public int CheckSeconds { get; set; } = 60;
}

/// <summary>
/// Re-checks the accounts behind open hub connections every HubSessions:CheckSeconds and closes the connections of
/// accounts that are now suspended, deleted or gone, so they stop receiving room messages (review L1).
/// </summary>
public sealed class HubSessionMonitor(HubConnections connections, IServiceScopeFactory scopes, IOptions<HubSessionOptions> options,
    ILogger<HubSessionMonitor> logger) : BackgroundService
{
    /// <summary>One check of every connected account. Returns the number of connections closed.</summary>
    public async Task<int> CheckOnceAsync(CancellationToken ct)
    {
        var closed = 0;
        await using var scope = scopes.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<SocialUserService>();
        foreach (var sub in connections.Users())
        {
            try
            {
                await users.FindAsync(sub, ct);
            }
            catch (ApiProblem problem) when (problem.Status == StatusCodes.Status403Forbidden)
            {
                var n = connections.Abort(sub);
                closed += n;
                logger.LogInformation("Closed {Count} hub connections of an account that is now {Code}", n, problem.Code);
            }
        }
        return closed;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, options.Value.CheckSeconds)));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await CheckOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Hub session check failed; retrying next interval");
            }
        }
    }
}
