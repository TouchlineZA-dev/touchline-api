using Touchline.Api.Social.Data;

namespace Touchline.Api.Social.Services;

/// <summary>A fan I've blocked. The list is private to me.</summary>
public sealed record BlockedFanView(int UserId, string Username, DateTimeOffset BlockedAt);

/// <summary>
/// Blocking (022). Blocks are private: nobody but the blocker can see them, and blocked fans aren't told. A blocked fan's
/// posts, replies, Calls and room messages still come back for the blocker, flagged blockedAuthor, so the app collapses
/// them with a show option. Stored as append-only block / unblock events; the latest per pair counts.
/// </summary>
public sealed class BlockService(Db db, SchemaInfo schema)
{
    public async Task<BlockedFanView> BlockAsync(int me, int userId, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw PostService.SchemaNotReady();
        if (userId == me) throw ApiProblem.BadRequest("cannot_block_self", "You can't block yourself.");
        var username = await db.ScalarAsync<string>("SELECT username FROM app.users WHERE id = @userId", new { userId }, ct)
            ?? throw ApiProblem.NotFound("user_not_found", "There's no user with that id.");
        if (!await IsBlockedAsync(me, userId, ct))
        {
            await db.ExecuteAsync("INSERT INTO social.blocks (blocker_id, blocked_id, action) VALUES (@me, @userId, 'block')", new { me, userId }, ct);
        }
        var at = await db.SingleAsync("SELECT created_at FROM social.blocks_current WHERE blocker_id = @me AND blocked_id = @userId",
            new { me, userId }, r => r.Get<DateTimeOffset>("created_at"), ct);
        return new BlockedFanView(userId, username, at);
    }

    /// <summary>Unblock. Unblocking someone who isn't blocked is fine (nothing changes).</summary>
    public async Task UnblockAsync(int me, int userId, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw PostService.SchemaNotReady();
        if (await IsBlockedAsync(me, userId, ct))
        {
            await db.ExecuteAsync("INSERT INTO social.blocks (blocker_id, blocked_id, action) VALUES (@me, @userId, 'unblock')", new { me, userId }, ct);
        }
    }

    public async Task<IReadOnlyList<BlockedFanView>> ListAsync(int me, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw PostService.SchemaNotReady();
        return await db.QueryAsync("""
            SELECT b.blocked_id, u.username, b.created_at FROM social.blocks_current b JOIN app.users u ON u.id = b.blocked_id
            WHERE b.blocker_id = @me ORDER BY b.created_at DESC
            """, new { me }, r => new BlockedFanView(r.Get<int>("blocked_id"), r.Get<string>("username"), r.Get<DateTimeOffset>("created_at")), ct);
    }

    private Task<bool> IsBlockedAsync(int me, int userId, CancellationToken ct) =>
        db.ScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM social.blocks_current WHERE blocker_id = @me AND blocked_id = @userId)", new { me, userId }, ct);
}
