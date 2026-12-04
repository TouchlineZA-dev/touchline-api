using System.Data.Common;
using Microsoft.Extensions.Options;
using Npgsql;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Users;
using Touchline.Social.Core;
using Touchline.Social.Core.Integrity;
using Touchline.Social.Core.Moderation;
using Touchline.Social.Core.Rooms;

namespace Touchline.Api.Social.Services;

/// <summary>
/// Live match rooms: one public room per fixture plus private watch-party rooms joined by invite code. Chat is
/// open from RoomOpensHoursBefore kickoff to RoomClosesHoursAfterKickoff after it (RoomRules.PhaseAt); outside that
/// window rooms are read-only. Messages are signed into chain room:{id}. Used by the REST routes and the hub.
/// A hidden room hides everything in it from everyone but moderators: its name and every message are placeholders,
/// nobody can join it on the hub or send to it (review M1).
/// </summary>
public sealed partial class RoomService(Db db, LedgerWriter ledger, TextPolicy text, LiveBroadcaster broadcast, ChatLimiter limiter, SchemaInfo schema,
    IOptions<SocialRules> rules, TimeProvider time)
{
    private SocialRules Rules => rules.Value;

    /// <summary>Rooms with what the caller may do. Membership counts only members who haven't left (022).</summary>
    private async Task<string> RoomSelectAsync(CancellationToken ct)
    {
        var fanZone = await schema.FanZoneAsync(ct);
        var members = FanZoneSql.Members(fanZone);
        return $"""
            SELECT r.id, r.fixture_id, r.kind, r.name, r.owner_id, r.invite_code, r.is_hidden, {(fanZone ? "r.closed_at" : "NULL::timestamptz AS closed_at")},
                   f.starting_at, f.state_id, f.home_score, f.away_score, h.name AS home_name, a.name AS away_name,
                   (r.kind = 'public' OR EXISTS (SELECT 1 FROM {members} m WHERE m.room_id = r.id AND m.user_id = @me::integer)) AS can_access,
                   EXISTS (SELECT 1 FROM {members} m WHERE m.room_id = r.id AND m.user_id = @me::integer) AS is_member
            FROM social.rooms r
            JOIN football.fixtures f ON f.id = r.fixture_id
            LEFT JOIN football.teams h ON h.id = f.home_team_id
            LEFT JOIN football.teams a ON a.id = f.away_team_id
            """;
    }

    private sealed record RoomRow(RoomView View, bool CanAccess);

    private RoomRow MapRoom(DbDataReader r, Viewer viewer)
    {
        var kickoff = r.Opt<DateTimeOffset>("starting_at");
        var hidden = r.Get<bool>("is_hidden");
        var withheld = hidden && !viewer.IsModerator;
        var member = r.Get<bool>("is_member");
        var kind = r.Get<string>("kind");
        var closedAt = r.Opt<DateTimeOffset>("closed_at");
        // A room its owner closed is read-only for good, whatever the clock says.
        var phase = closedAt is not null ? RoomPhase.Closed : RoomRules.PhaseAt(kickoff, time.GetUtcNow(), Rules);
        var view = new RoomView(r.Get<long>("id"), r.Get<int>("fixture_id"), kind, withheld ? null : r.Get<string>("name"),
            viewer.Id is not null && r.Opt<int>("owner_id") == viewer.Id, member, kind == "private" && member && !hidden ? r.Get<string>("invite_code") : null,
            PhaseName(phase), kickoff, kickoff?.AddHours(-Rules.RoomOpensHoursBefore), kickoff?.AddHours(Rules.RoomClosesHoursAfterKickoff),
            r.Get<string?>("home_name"), r.Get<string?>("away_name"),
            new ScoreView(r.Opt<short>("home_score"), r.Opt<short>("away_score"), r.Opt<short>("state_id")), hidden)
        {
            ClosedAt = closedAt,
        };
        return new RoomRow(view, r.Get<bool>("can_access"));
    }

    public static string PhaseName(RoomPhase phase) => phase switch
    {
        RoomPhase.NotOpen => "not_open",
        RoomPhase.Open => "open",
        _ => "closed",
    };

    /// <summary>The room, if the caller may see it: public, or a member of the private room.</summary>
    public async Task<RoomView> GetAsync(long roomId, Viewer viewer, CancellationToken ct) => (await RequireAccessAsync(roomId, viewer, ct)).View;

    private async Task<RoomRow> RequireAccessAsync(long roomId, Viewer viewer, CancellationToken ct)
    {
        var row = await db.SingleAsync($"{await RoomSelectAsync(ct)} WHERE r.id = @roomId", new { roomId, me = viewer.Id }, r => MapRoom(r, viewer), ct)
            ?? throw ApiProblem.NotFound("room_not_found", "There's no room with that id.");
        if (!row.CanAccess) throw ApiProblem.Forbidden("not_a_member", "This is a private room. Join it with its invite code first.");
        return row;
    }

    /// <summary>
    /// The fixture's public room and the caller's private rooms for it. A signed-in visit creates the public room on first
    /// use; an anonymous visit only reads (review I5), so before anyone signed in has opened it the list may be empty.
    /// </summary>
    public async Task<IReadOnlyList<RoomView>> ListForFixtureAsync(int fixtureId, Viewer viewer, CancellationToken ct)
    {
        if (viewer.Id is not null) await PublicRoomIdAsync(fixtureId, ct);
        else await FixtureNameAsync(fixtureId, ct);   // 404 fixture_not_found
        var members = FanZoneSql.Members(await schema.FanZoneAsync(ct));
        return await db.QueryAsync($"""
            {await RoomSelectAsync(ct)}
            WHERE r.fixture_id = @fixtureId
              AND (r.kind = 'public' OR EXISTS (SELECT 1 FROM {members} m WHERE m.room_id = r.id AND m.user_id = @me::integer))
            ORDER BY (r.kind = 'public') DESC, r.id
            """, new { fixtureId, me = viewer.Id }, r => MapRoom(r, viewer).View, ct);
    }

    /// <summary>Get-or-create the public room ("Home v Away"); 404 fixture_not_found.</summary>
    public async Task<long> PublicRoomIdAsync(int fixtureId, CancellationToken ct)
    {
        var existing = await db.ScalarAsync<long?>("SELECT id FROM social.rooms WHERE fixture_id = @fixtureId AND kind = 'public'", new { fixtureId }, ct);
        if (existing is not null) return existing.Value;
        var name = await FixtureNameAsync(fixtureId, ct);
        await db.ExecuteAsync("""
            INSERT INTO social.rooms (fixture_id, kind, name) VALUES (@fixtureId, 'public', @name)
            ON CONFLICT (fixture_id) WHERE kind = 'public' DO NOTHING
            """, new { fixtureId, name }, ct);
        return (await db.ScalarAsync<long?>("SELECT id FROM social.rooms WHERE fixture_id = @fixtureId AND kind = 'public'", new { fixtureId }, ct))!.Value;
    }

    /// <summary>A private watch-party room with an invite code; the owner is its first member.</summary>
    public async Task<RoomView> CreatePrivateAsync(int fixtureId, int owner, string? name, CancellationToken ct)
    {
        var cleanName = (await text.CheckAsync(owner, ct, new TextField(name, "The room name", 60, SingleLine: true)))[0];
        await FixtureNameAsync(fixtureId, ct);
        var roomId = await db.InTransactionAsync(async tx =>
        {
            // Serialise this owner's creations for this fixture so the limit can't be passed by sending two at once.
            await tx.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtextextended('rooms:' || @owner || ':' || @fixtureId, 0))", new { owner, fixtureId }, ct);
            var count = await tx.ScalarAsync<long>("SELECT count(*) FROM social.rooms WHERE fixture_id = @fixtureId AND owner_id = @owner", new { fixtureId, owner }, ct);
            if (count >= Rules.PrivateRoomsPerUserPerFixture)
                throw ApiProblem.Conflict("room_limit_reached", $"You can have at most {Rules.PrivateRoomsPerUserPerFixture} private rooms per match.");
            for (var attempt = 0; ; attempt++)
            {
                var code = RoomRules.NewInviteCode();
                // A code collision (32^8 codes) is retried with a new code; a savepoint keeps the transaction usable.
                await tx.ExecuteAsync("SAVEPOINT invite", null, ct);
                try
                {
                    var id = await tx.ScalarAsync<long>("""
                        INSERT INTO social.rooms (fixture_id, kind, name, owner_id, invite_code) VALUES (@fixtureId, 'private', @cleanName, @owner, @code) RETURNING id
                        """, new { fixtureId, cleanName, owner, code }, ct);
                    await tx.ExecuteAsync("INSERT INTO social.room_members (room_id, user_id) VALUES (@id, @owner)", new { id, owner }, ct);
                    return id;
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && attempt < 5)
                {
                    await tx.ExecuteAsync("ROLLBACK TO SAVEPOINT invite", null, ct);
                }
            }
        }, ct);
        return await GetAsync(roomId, Viewer.Of(owner), ct);
    }

    /// <summary>Join a private room by its invite code (case and spaces don't matter).</summary>
    public async Task<RoomView> JoinAsync(int me, string? code, CancellationToken ct)
    {
        var normalized = (code ?? "").Replace(" ", "").Replace("-", "").Trim().ToUpperInvariant();
        if (!RoomRules.IsInviteCode(normalized)) throw ApiProblem.NotFound("room_not_found", "That invite code isn't valid.");
        var fanZone = await schema.FanZoneAsync(ct);
        var room = await db.SingleAsync($"SELECT id, is_hidden, {(fanZone ? "closed_at" : "NULL::timestamptz AS closed_at")} FROM social.rooms WHERE invite_code = @normalized",
            new { normalized }, r => (Id: r.Get<long>("id"), Hidden: r.Get<bool>("is_hidden"), Closed: r.Opt<DateTimeOffset>("closed_at") is not null), ct);
        if (room == default) throw ApiProblem.NotFound("room_not_found", "That invite code isn't valid.");
        if (room.Hidden) throw RoomHidden();
        if (room.Closed) throw ApiProblem.Conflict("room_closed", "The owner closed this room.");
        await db.InTransactionAsync(async tx =>
        {
            var inserted = await tx.ExecuteAsync("INSERT INTO social.room_members (room_id, user_id) VALUES (@id, @me) ON CONFLICT DO NOTHING", new { id = room.Id, me }, ct);
            // Someone who left and comes back: their member row is still there, so a rejoin event makes them a member again.
            if (inserted == 0 && fanZone
                && !await tx.ScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM social.room_members_current WHERE room_id = @id AND user_id = @me)", new { id = room.Id, me }, ct))
            {
                await tx.ExecuteAsync("INSERT INTO social.room_events (room_id, actor_id, kind) VALUES (@id, @me, 'rejoin')", new { id = room.Id, me }, ct);
            }
        }, ct);
        return await GetAsync(room.Id, Viewer.Of(me), ct);
    }

    /// <summary>
    /// A message is hidden when it is hidden itself OR its room is (review M1); the placeholder withholds body and author
    /// from everyone but moderators.
    /// </summary>
    private async Task<string> MessageSelectAsync(CancellationToken ct) => $"""
        SELECT m.id, m.room_id, m.body, m.author_id, u.username, m.created_at, (m.is_hidden OR r.is_hidden) AS any_hidden,
               m.content_hash, m.key_id, m.ledger_seq,
               {FanZoneSql.Removed(await schema.FanZoneAsync(ct), "room_message", "m.id")} AS removed,
               {FanZoneSql.BlockedByMe(await schema.FanZoneAsync(ct), "m.author_id")} AS blocked_author,
               {IntegritySql.Verified(await schema.HardeningAsync(ct), RecordTypes.RoomMessage, "m.id", "m.ledger_seq", "'room:' || m.room_id")} AS verified
        FROM social.room_messages m JOIN social.rooms r ON r.id = m.room_id JOIN app.users u ON u.id = m.author_id
        """;

    public static Func<DbDataReader, MessageView> MessageMapper(Viewer viewer) => r =>
    {
        var hidden = r.Get<bool>("any_hidden");
        var removed = r.Get<bool>("removed");
        var withheld = (hidden || removed) && !viewer.IsModerator;
        return new MessageView(r.Get<long>("id"), r.Get<long>("room_id"), withheld || removed ? null : r.Get<string>("body"),
            withheld ? null : new AuthorView(r.Get<int>("author_id"), r.Get<string>("username")), r.Get<DateTimeOffset>("created_at"), hidden,
            IntegrityView.From(r.Get<byte[]>("content_hash"), r.Get<string>("key_id"), r.Get<long>("ledger_seq")))
        {
            Verified = r.Opt<bool>("verified"),
            Removed = removed,
            BlockedAuthor = !removed && r.Get<bool>("blocked_author"),
        };
    };

    /// <summary>History, newest first; pass the oldest id you have as <paramref name="before"/> for the next page.</summary>
    public async Task<IReadOnlyList<MessageView>> MessagesAsync(long roomId, Viewer viewer, long? before, CancellationToken ct)
    {
        await RequireAccessAsync(roomId, viewer, ct);
        return await db.QueryAsync($"{await MessageSelectAsync(ct)} WHERE m.room_id = @roomId AND (@before::bigint IS NULL OR m.id < @before::bigint) ORDER BY m.id DESC LIMIT @limit",
            new { roomId, before, limit = Rules.RoomHistoryPageSize, me = viewer.Id }, MessageMapper(viewer), ct);
    }

    /// <summary>The fixture's feed so far, oldest first (match facts, not fans' words, so it stays readable in a hidden room).</summary>
    public async Task<IReadOnlyList<FeedItemView>> FeedAsync(long roomId, Viewer viewer, CancellationToken ct)
    {
        var room = await RequireAccessAsync(roomId, viewer, ct);
        return await FeedForFixtureAsync(room.View.FixtureId, ct);
    }

    public Task<List<FeedItemView>> FeedForFixtureAsync(int fixtureId, CancellationToken ct) =>
        db.QueryAsync("""
            SELECT id, fixture_id, kind, minute, extra_minute, team_id, text, home_score, away_score, created_at
            FROM social.live_feed WHERE fixture_id = @fixtureId ORDER BY id
            """, new { fixtureId }, MapFeed, ct);

    public static FeedItemView MapFeed(DbDataReader r) => new(r.Get<long>("id"), r.Get<int>("fixture_id"), r.Get<string>("kind"),
        r.Opt<short>("minute"), r.Opt<short>("extra_minute"), r.Opt<int>("team_id"), r.Get<string>("text"),
        r.Opt<short>("home_score"), r.Opt<short>("away_score"), r.Get<DateTimeOffset>("created_at"));

    /// <summary>
    /// JoinRoom on the hub: the room, the latest messages and the feed so far. Refused for a hidden room (review M1) and
    /// limited per fan (review L1: each join reads the history and the whole feed).
    /// </summary>
    public async Task<JoinRoomResult> JoinViewAsync(long roomId, Viewer viewer, CancellationToken ct)
    {
        limiter.RequireJoin(viewer.Id ?? 0);
        var room = await RequireAccessAsync(roomId, viewer, ct);
        if (room.View.IsHidden) throw RoomHidden();
        var messages = await db.QueryAsync($"{await MessageSelectAsync(ct)} WHERE m.room_id = @roomId ORDER BY m.id DESC LIMIT @limit",
            new { roomId, limit = Rules.RoomHistoryPageSize, me = viewer.Id }, MessageMapper(viewer), ct);
        return new JoinRoomResult(room.View, messages, await FeedForFixtureAsync(room.View.FixtureId, ct));
    }

    /// <summary>
    /// Sends a message (hub SendMessage and the REST fallback): access, open phase, rate limit, cleaned and filtered
    /// text, signed into chain room:{id}, then broadcast as "message" to the room.
    /// </summary>
    public async Task<MessageView> SendAsync(long roomId, int me, string? body, CancellationToken ct)
    {
        var viewer = Viewer.Of(me);
        var room = await RequireAccessAsync(roomId, viewer, ct);
        RequireOpen(room.View);
        var cleaned = (await text.CheckAsync(me, ct, new TextField(body, "The message", Rules.MessageMaxLength)))[0];
        limiter.RequireMessage(me);
        var id = await ledger.InSignedTransactionAsync(async tx =>
        {
            var id = await tx.ScalarAsync<long>("SELECT nextval('social.room_messages_id_seq')", null, ct);
            var at = Timestamps.Now(time);
            var entry = await ledger.AppendAsync(tx, Chains.Room(roomId), RecordTypes.RoomMessage, id, Records.RoomMessage(id, roomId, me, cleaned, at), at, ct);
            await tx.ExecuteAsync("""
                INSERT INTO social.room_messages (id, room_id, author_id, body, created_at, content_hash, signature, key_id, ledger_seq)
                VALUES (@id, @roomId, @me, @cleaned, @at, @hash, @signature, @keyId, @seq)
                """, new { id, roomId, me, cleaned, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
            return id;
        }, ct);
        var message = (await db.SingleAsync($"{await MessageSelectAsync(ct)} WHERE m.id = @id", new { id, me = viewer.Id }, MessageMapper(viewer), ct))!;
        await broadcast.MessageAsync(message, ct);
        return message;
    }

    /// <summary>An ephemeral reaction: a key from RoomRules.Reactions, 1 per second per user, broadcast and not stored.</summary>
    public async Task ReactAsync(long roomId, int me, string? key, CancellationToken ct)
    {
        if (key is null || !RoomRules.Reactions.Contains(key))
            throw ApiProblem.BadRequest("invalid_reaction", $"Reactions are one of: {string.Join(", ", RoomRules.Reactions.Order())}.");
        var room = await RequireAccessAsync(roomId, Viewer.Of(me), ct);
        RequireOpen(room.View);
        await text.EnsureCanWriteAsync(me, ct);
        limiter.RequireReaction(me);
        await broadcast.ReactionAsync(new ReactionEvent(roomId, key, me, time.GetUtcNow()), ct);
    }

    public static ApiProblem RoomHidden() => ApiProblem.Conflict("room_hidden", "This room has been closed by a moderator.");

    private static void RequireOpen(RoomView room)
    {
        if (room.IsHidden) throw RoomHidden();
        if (room.Phase != "open")
        {
            throw ApiProblem.Conflict("room_closed", room.Phase == "not_open"
                ? $"Chat opens at {room.OpensAt:yyyy-MM-dd HH:mm} UTC."
                : "Chat for this match has closed. The room is read-only.");
        }
    }

    private async Task<string> FixtureNameAsync(int fixtureId, CancellationToken ct)
    {
        var name = await db.ScalarAsync<string>("""
            SELECT COALESCE(h.name, 'Home') || ' v ' || COALESCE(a.name, 'Away') FROM football.fixtures f
            LEFT JOIN football.teams h ON h.id = f.home_team_id LEFT JOIN football.teams a ON a.id = f.away_team_id
            WHERE f.id = @fixtureId
            """, new { fixtureId }, ct) ?? throw ApiProblem.NotFound("fixture_not_found", "There's no fixture with that id.");
        return TextRules.Truncate(name, 60);
    }
}
