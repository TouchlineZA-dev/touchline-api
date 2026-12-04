using Touchline.Api.Social.Users;

namespace Touchline.Api.Social.Services;

/// <summary>Replies to my posts, with how many I haven't seen yet (022).</summary>
public sealed record RepliesToMe(IReadOnlyList<PostView> Items, int Page, int PageSize, bool HasMore, int UnseenCount);

/// <summary>"My activity" reads (022): my posts and the replies to them.</summary>
public sealed partial class PostService
{
    /// <summary>Posts I wrote (takes, replies and Call posts), newest first. Hidden ones are included, marked isHidden.</summary>
    public async Task<Paged<PostView>> AuthoredByAsync(int userId, int? page, int? pageSize, CancellationToken ct)
    {
        var viewer = Viewer.Of(userId);
        var (p, size, offset, fetch) = Paging.Of(page, pageSize);
        var rows = await db.QueryAsync($"{await SelectAsync(ct)} WHERE p.author_id = @userId ORDER BY p.created_at DESC, p.id DESC LIMIT @fetch OFFSET @offset",
            new { userId, me = userId, fetch, offset }, Mapper(viewer), ct);
        return Paging.Make(await calls.AttachAsync(rows, viewer, ct), p, size);
    }

    /// <summary>
    /// Replies other fans wrote to my top-level posts, newest first, and how many are newer than my last "seen" marker.
    /// Replies from fans I've blocked are included, flagged blockedAuthor, but never counted as unseen.
    /// </summary>
    public async Task<RepliesToMe> RepliesToAsync(int userId, int? page, int? pageSize, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw SchemaNotReady();
        var viewer = Viewer.Of(userId);
        var (p, size, offset, fetch) = Paging.Of(page, pageSize);
        const string filter = "p.parent_id IN (SELECT mine.id FROM social.posts mine WHERE mine.author_id = @userId) AND p.author_id <> @userId";
        var rows = await db.QueryAsync($"{await SelectAsync(ct)} WHERE {filter} ORDER BY p.id DESC LIMIT @fetch OFFSET @offset",
            new { userId, me = userId, fetch, offset }, Mapper(viewer), ct);
        var unseen = await db.ScalarAsync<long>($"""
            SELECT count(*) FROM social.posts p
            WHERE {filter}
              AND p.id > COALESCE((SELECT s.seen_post_id FROM social.reply_seen s WHERE s.user_id = @userId ORDER BY s.id DESC LIMIT 1), 0)
              AND NOT EXISTS (SELECT 1 FROM social.author_removals ar WHERE ar.target_type = 'post' AND ar.target_id = p.id)
              AND NOT {Data.FanZoneSql.BlockedByMe(true, "p.author_id")}
            """, new { userId, me = userId }, ct);
        var paged = Paging.Make(await calls.AttachAsync(rows, viewer, ct), p, size);
        return new RepliesToMe(paged.Items, paged.Page, paged.PageSize, paged.HasMore, (int)unseen);
    }

    /// <summary>Marks replies as seen up to <paramref name="upToPostId"/> (default: the newest reply to me). Never moves backwards.</summary>
    public async Task<int> MarkRepliesSeenAsync(int userId, long? upToPostId, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw SchemaNotReady();
        var newest = await db.ScalarAsync<long?>("""
            SELECT max(p.id) FROM social.posts p
            WHERE p.parent_id IN (SELECT mine.id FROM social.posts mine WHERE mine.author_id = @userId) AND p.author_id <> @userId
            """, new { userId }, ct) ?? 0;
        var current = await db.ScalarAsync<long?>("SELECT seen_post_id FROM social.reply_seen WHERE user_id = @userId ORDER BY id DESC LIMIT 1", new { userId }, ct) ?? 0;
        var target = Math.Min(upToPostId ?? newest, newest);
        if (target > current)
        {
            await db.ExecuteAsync("INSERT INTO social.reply_seen (user_id, seen_post_id) VALUES (@userId, @target)", new { userId, target }, ct);
        }
        return (await RepliesToAsync(userId, 1, 1, ct)).UnseenCount;
    }
}
