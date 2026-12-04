using Npgsql;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Users;
using Touchline.Social.Core.Integrity;
using Touchline.Social.Core.Moderation;
using Touchline.Social.Core.Rooms;

namespace Touchline.Api.Social.Services;

/// <summary>Private room management and message removal (migration 022).</summary>
public sealed partial class RoomService
{
    /// <summary>A private room the caller owns, not hidden and not closed. 404 room_not_found, 403 not_owner, 409 public_room / room_closed.</summary>
    private async Task<RoomView> RequireOwnedOpenAsync(long roomId, int me, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw PostService.SchemaNotReady();
        var room = await GetAsync(roomId, Viewer.Of(me), ct);
        if (room.Kind != "private") throw PublicRoom("A match's public room can't be changed.");
        if (!room.IsOwner) throw ApiProblem.Forbidden("not_owner", "Only the room's owner can do this.");
        if (room.IsHidden) throw RoomHidden();
        if (room.ClosedAt is not null) throw ApiProblem.Conflict("room_closed", "This room is closed.");
        return room;
    }

    private static ApiProblem PublicRoom(string detail) => ApiProblem.Conflict("public_room", detail);

    /// <summary>The owner renames a private room (the name goes through the language and link policy).</summary>
    public async Task<RoomView> RenameAsync(long roomId, int me, string? name, CancellationToken ct)
    {
        var cleanName = (await text.CheckAsync(me, ct, new TextField(name, "The room name", 60, SingleLine: true)))[0];
        await RequireOwnedOpenAsync(roomId, me, ct);
        await db.InTransactionAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE social.rooms SET name = @cleanName WHERE id = @roomId", new { roomId, cleanName }, ct);
            await tx.ExecuteAsync("INSERT INTO social.room_events (room_id, actor_id, kind, detail) VALUES (@roomId, @me, 'rename', @cleanName)",
                new { roomId, me, cleanName }, ct);
        }, ct);
        await broadcast.RoomUpdatedAsync(new RoomUpdatedEvent(roomId, cleanName, false), ct);
        return await GetAsync(roomId, Viewer.Of(me), ct);
    }

    /// <summary>The owner replaces the invite code; the old code stops working at once. Members stay members.</summary>
    public async Task<RoomView> ResetInviteCodeAsync(long roomId, int me, CancellationToken ct)
    {
        await RequireOwnedOpenAsync(roomId, me, ct);
        await db.InTransactionAsync(async tx =>
        {
            for (var attempt = 0; ; attempt++)
            {
                var code = RoomRules.NewInviteCode();
                // A code collision is retried with a new code; a savepoint keeps the transaction usable.
                await tx.ExecuteAsync("SAVEPOINT invite", null, ct);
                try
                {
                    await tx.ExecuteAsync("UPDATE social.rooms SET invite_code = @code WHERE id = @roomId", new { roomId, code }, ct);
                    break;
                }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation && attempt < 5)
                {
                    await tx.ExecuteAsync("ROLLBACK TO SAVEPOINT invite", null, ct);
                }
            }
            await tx.ExecuteAsync("INSERT INTO social.room_events (room_id, actor_id, kind) VALUES (@roomId, @me, 'reset_code')", new { roomId, me }, ct);
        }, ct);
        return await GetAsync(roomId, Viewer.Of(me), ct);
    }

    /// <summary>The owner closes a private room for good: everything stays readable, nothing more can be sent.</summary>
    public async Task<RoomView> CloseAsync(long roomId, int me, CancellationToken ct)
    {
        await RequireOwnedOpenAsync(roomId, me, ct);
        await db.InTransactionAsync(async tx =>
        {
            await tx.ExecuteAsync("UPDATE social.rooms SET closed_at = now() WHERE id = @roomId", new { roomId }, ct);
            await tx.ExecuteAsync("INSERT INTO social.room_events (room_id, actor_id, kind) VALUES (@roomId, @me, 'close')", new { roomId, me }, ct);
        }, ct);
        await broadcast.RoomUpdatedAsync(new RoomUpdatedEvent(roomId, null, true), ct);
        return await GetAsync(roomId, Viewer.Of(me), ct);
    }

    /// <summary>A member leaves a private room (the owner can't: close it instead). They can come back with the code.</summary>
    public async Task LeaveAsync(long roomId, int me, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw PostService.SchemaNotReady();
        var room = await GetAsync(roomId, Viewer.Of(me), ct);
        if (room.Kind != "private") throw PublicRoom("There's nothing to leave in a public room.");
        if (!room.IsMember) throw ApiProblem.Forbidden("not_a_member", "You're not a member of this room.");
        if (room.IsOwner) throw ApiProblem.Conflict("owner_cannot_leave", "The owner can't leave their own room. Close it instead.");
        await db.ExecuteAsync("INSERT INTO social.room_events (room_id, actor_id, kind) VALUES (@roomId, @me, 'leave')", new { roomId, me }, ct);
    }

    /// <summary>The private rooms I'm currently a member of, newest match first.</summary>
    public async Task<IReadOnlyList<RoomView>> MyRoomsAsync(int me, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw PostService.SchemaNotReady();
        var viewer = Viewer.Of(me);
        return await db.QueryAsync($"""
            {await RoomSelectAsync(ct)}
            WHERE r.kind = 'private' AND EXISTS (SELECT 1 FROM social.room_members_current m WHERE m.room_id = r.id AND m.user_id = @me::integer)
            ORDER BY f.starting_at DESC NULLS LAST, r.id DESC
            LIMIT 100
            """, new { me }, r => MapRoom(r, viewer).View, ct);
    }

    /// <summary>A private room's current members (members and moderators only), owner first.</summary>
    public async Task<IReadOnlyList<RoomMemberView>> MembersAsync(long roomId, Viewer viewer, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw PostService.SchemaNotReady();
        var room = await GetAsync(roomId, viewer, ct);
        if (room.Kind != "private") throw PublicRoom("A public room has no member list.");
        if (!room.IsMember && !viewer.IsModerator) throw ApiProblem.Forbidden("not_a_member", "Only members can see who's in this room.");
        return await db.QueryAsync("""
            SELECT m.user_id, u.username, m.joined_at, (r.owner_id = m.user_id) AS is_owner
            FROM social.room_members_current m JOIN social.rooms r ON r.id = m.room_id JOIN app.users u ON u.id = m.user_id
            WHERE m.room_id = @roomId
            ORDER BY (r.owner_id = m.user_id) DESC, m.joined_at, m.user_id
            """, new { roomId }, r => new RoomMemberView(r.Get<int>("user_id"), r.Get<string>("username"), r.Get<bool>("is_owner"),
                r.Get<DateTimeOffset>("joined_at")), ct);
    }

    /// <summary>
    /// The author removes their own message: a signed author_remove record in the room's chain, then "message_removed" to
    /// the room (no text). The message row is never changed.
    /// </summary>
    public async Task<MessageView> RemoveMessageAsync(long roomId, long messageId, int me, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw PostService.SchemaNotReady();
        var viewer = Viewer.Of(me);
        await RequireAccessAsync(roomId, viewer, ct);
        var author = await db.ScalarAsync<int?>("SELECT author_id FROM social.room_messages WHERE id = @messageId AND room_id = @roomId",
            new { messageId, roomId }, ct) ?? throw ApiProblem.NotFound("message_not_found", "There's no message with that id in this room.");
        if (author != me) throw ApiProblem.Forbidden("not_author", "Only the author can remove a message.");
        try
        {
            await ledger.InSignedTransactionAsync(tx => AuthorRemovals.WriteAsync(tx, ledger, time, Chains.Room(roomId), "room_message", messageId, me, ct), ct);
        }
        catch (PostgresException ex) when (ex.ConstraintName == "uq_author_removals_target")
        {
            throw ApiProblem.Conflict("message_removed", "You already removed this message.");
        }
        await broadcast.MessageRemovedAsync(new MessageRemovedEvent(roomId, messageId), ct);
        return (await db.SingleAsync($"{await MessageSelectAsync(ct)} WHERE m.id = @messageId", new { messageId, me }, MessageMapper(viewer), ct))!;
    }
}
