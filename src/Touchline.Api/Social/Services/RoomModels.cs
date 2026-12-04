namespace Touchline.Api.Social.Services;

/// <summary>
/// A live match room. InviteCode is shown only to members of a private room. Phase: not_open, open or closed
/// (read-only); OpensAt/ClosesAt say when chat runs. A hidden room keeps its id; its name is withheld.
/// </summary>
public sealed record RoomView(long Id, int FixtureId, string Kind, string? Name, bool IsOwner, bool IsMember, string? InviteCode, string Phase,
    DateTimeOffset? Kickoff, DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, string? HomeTeam, string? AwayTeam, ScoreView Score, bool IsHidden)
{
    /// <summary>When the owner closed this private room (022): read-only from then on, phase "closed".</summary>
    public DateTimeOffset? ClosedAt { get; init; }
}

public sealed record ScoreView(short? Home, short? Away, short? StateId);

/// <summary>A chat message. Hidden messages are placeholders (no body, no author).</summary>
public sealed record MessageView(long Id, long RoomId, string? Body, AuthorView? Author, DateTimeOffset CreatedAt, bool IsHidden, IntegrityView Integrity)
{
    /// <summary>The background verifier checked this record: true, false (failed and hidden), or null (not checked yet).</summary>
    public bool? Verified { get; init; }

    /// <summary>
    /// The author removed it (a signed author_remove record). Body is null for everyone, moderators included; the row,
    /// its hash and its ledger entry stay, so it can still be verified. Apps show "Removed by the author".
    /// </summary>
    public bool Removed { get; init; }

    /// <summary>
    /// The caller has blocked this author. The content is still returned, so the app can collapse it ("Hidden: you blocked
    /// this fan") with a show option. Only the blocker ever sees this flag.
    /// </summary>
    public bool BlockedAuthor { get; init; }
}

/// <summary>A current member of a private room.</summary>
public sealed record RoomMemberView(int UserId, string Username, bool IsOwner, DateTimeOffset JoinedAt);

/// <summary>The "room_hidden" event: a moderator closed the room; leave it.</summary>
public sealed record RoomHiddenEvent(long RoomId);

/// <summary>A line of the live match feed (goal, card, VAR, phase).</summary>
public sealed record FeedItemView(long Id, int FixtureId, string Kind, short? Minute, short? ExtraMinute, int? TeamId, string Text,
    short? HomeScore, short? AwayScore, DateTimeOffset CreatedAt);

/// <summary>What JoinRoom returns: the room, the latest messages (newest first) and the feed so far (oldest first).</summary>
public sealed record JoinRoomResult(RoomView Room, IReadOnlyList<MessageView> Messages, IReadOnlyList<FeedItemView> Feed);

/// <summary>The "reaction" event: an ephemeral burst, not stored.</summary>
public sealed record ReactionEvent(long RoomId, string Key, int UserId, DateTimeOffset At);

/// <summary>The "feed" event: a new feed line and the score at that moment.</summary>
public sealed record FeedEvent(long RoomId, FeedItemView Item, ScoreView Score);

/// <summary>The "message_hidden" event (Sprint 7): a moderator hid a message; remove it from the screen.</summary>
public sealed record MessageHiddenEvent(long RoomId, long MessageId);

/// <summary>The "message_removed" event (022): the author removed a message; show "Removed by the author". Never carries the text.</summary>
public sealed record MessageRemovedEvent(long RoomId, long MessageId);

/// <summary>The "room_updated" event (022): the owner renamed or closed a private room.</summary>
public sealed record RoomUpdatedEvent(long RoomId, string? Name, bool Closed);
