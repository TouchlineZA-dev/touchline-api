namespace Touchline.Api.Social.Services;

/// <summary>
/// Pushes live events to the rooms' SignalR groups (implemented by Hubs/HubBroadcaster). Groups are per process:
/// with more than one instance, a client connected to another instance doesn't get the event until a Redis
/// backplane is added (sprint-4 report, decision for the team).
/// </summary>
public abstract class LiveBroadcaster
{
    public abstract Task MessageAsync(MessageView message, CancellationToken ct);

    public abstract Task ReactionAsync(ReactionEvent reaction, CancellationToken ct);

    public abstract Task FeedAsync(FeedEvent feed, CancellationToken ct);

    public abstract Task MessageHiddenAsync(MessageHiddenEvent hidden, CancellationToken ct);

    /// <summary>A moderator hid a room: tell everyone in it ("room_hidden") and take every connection out of its group.</summary>
    public abstract Task RoomHiddenAsync(RoomHiddenEvent hidden, CancellationToken ct);

    /// <summary>The author removed a message ("message_removed", 022). Never carries the text.</summary>
    public abstract Task MessageRemovedAsync(MessageRemovedEvent removed, CancellationToken ct);

    /// <summary>The owner renamed or closed a private room ("room_updated", 022).</summary>
    public abstract Task RoomUpdatedAsync(RoomUpdatedEvent updated, CancellationToken ct);
}
