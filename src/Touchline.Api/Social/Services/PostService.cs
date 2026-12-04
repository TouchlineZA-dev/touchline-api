using System.Data.Common;
using Microsoft.Extensions.Options;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Users;
using Touchline.Social.Core;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>A post just written: its id, time and ledger entry.</summary>
public sealed record WrittenPost(long Id, DateTimeOffset CreatedAt, LedgerAppend Entry);

/// <summary>Posts, replies, edits (as signed revisions) and upvotes. Every published write is signed and chained.</summary>
public sealed partial class PostService(Db db, LedgerWriter ledger, TextPolicy text, CallReader calls, SchemaInfo schema, IOptions<SocialRules> rules,
    TimeProvider time)
{
    private SocialRules Rules => rules.Value;

    /// <summary>
    /// Selects everything a <see cref="PostView"/> needs. @me is the caller's user id or NULL; whether the caller is a
    /// moderator (applied when mapping). A post is hidden when it is hidden itself OR its thread is (review M1): the placeholder then withholds
    /// body and author from everyone but moderators.
    /// </summary>
    private async Task<string> SelectAsync(CancellationToken ct)
    {
        var hardening = await schema.HardeningAsync(ct);
        var fanZone = await schema.FanZoneAsync(ct);
        return $"""
            SELECT p.id, p.thread_id, p.parent_id, p.kind, p.body, p.author_id, u.username, p.created_at, p.edited_at, p.revision_count,
                   {FanZoneSql.Removed(fanZone, "post", "p.id")} AS removed, {FanZoneSql.BlockedByMe(fanZone, "p.author_id")} AS blocked_author,
                   p.upvotes, p.reply_count, (p.is_hidden OR t.is_hidden) AS any_hidden, p.content_hash, p.key_id, p.ledger_seq,
                   r.body AS latest_body,
                   CASE WHEN @me::integer IS NULL THEN NULL
                        ELSE COALESCE((SELECT v.value = 1 FROM social.post_votes v WHERE v.post_id = p.id AND v.user_id = @me::integer), false) END AS upvoted_by_me,
                   {IntegritySql.Verified(hardening, RecordTypes.Post, "p.id", "p.ledger_seq", "'thread:' || p.thread_id")} AS verified
            FROM social.posts p
            JOIN social.threads t ON t.id = p.thread_id
            JOIN app.users u ON u.id = p.author_id
            LEFT JOIN LATERAL (
                SELECT pr.body FROM social.post_revisions pr WHERE pr.post_id = p.id ORDER BY pr.revision_no DESC LIMIT 1
            ) r ON true
            """;
    }

    private static Func<DbDataReader, PostView> Mapper(Viewer viewer) => r =>
    {
        var hidden = r.Get<bool>("any_hidden");
        var removed = r.Get<bool>("removed");
        // A removed post's text is never returned, not even to moderators; who wrote it stays visible to moderators only.
        var withheld = (hidden || removed) && !viewer.IsModerator;
        return new PostView(
            r.Get<long>("id"), r.Get<long>("thread_id"), r.Opt<long>("parent_id"), r.Get<string>("kind"),
            withheld || removed ? null : r.Get<string?>("latest_body") ?? r.Get<string>("body"),
            withheld ? null : new AuthorView(r.Get<int>("author_id"), r.Get<string>("username")),
            r.Get<DateTimeOffset>("created_at"), r.Opt<DateTimeOffset>("edited_at"), r.Get<int>("revision_count"),
            r.Get<int>("upvotes"), r.Get<int>("reply_count"), hidden, r.Opt<bool>("upvoted_by_me"),
            IntegrityView.From(r.Get<byte[]>("content_hash"), r.Get<string>("key_id"), r.Get<long>("ledger_seq")))
        {
            Verified = r.Opt<bool>("verified"),
            Removed = removed,
            BlockedAuthor = !removed && r.Get<bool>("blocked_author"),
        };
    };

    public async Task<PostView> GetAsync(long id, Viewer viewer, CancellationToken ct)
    {
        var post = await db.SingleAsync($"{await SelectAsync(ct)} WHERE p.id = @id", new { id, me = viewer.Id }, Mapper(viewer), ct)
            ?? throw ApiProblem.NotFound("post_not_found", "There's no post with that id.");
        return (await calls.AttachAsync([post], viewer, ct))[0];
    }

    /// <summary>Top-level posts of a thread (replies are counted, not listed). sort: new (default) or top.</summary>
    public async Task<Paged<PostView>> ListAsync(long threadId, string? sort, int? page, int? pageSize, Viewer viewer, CancellationToken ct)
    {
        await RequireThreadAsync(threadId, ct);
        var order = sort?.ToLowerInvariant() switch
        {
            null or "" or "new" => "p.created_at DESC, p.id DESC",
            "top" => "p.upvotes DESC, p.created_at DESC, p.id DESC",
            _ => throw ApiProblem.BadRequest("invalid_request", "sort must be 'new' or 'top'."),
        };
        var (p, size, offset, fetch) = Paging.Of(page, pageSize);
        var rows = await db.QueryAsync($"{await SelectAsync(ct)} WHERE p.thread_id = @threadId AND p.parent_id IS NULL ORDER BY {order} LIMIT @fetch OFFSET @offset",
            new { threadId, me = viewer.Id, fetch, offset }, Mapper(viewer), ct);
        return Paging.Make(await calls.AttachAsync(rows, viewer, ct), p, size);
    }

    /// <summary>Replies to a top-level post, oldest first.</summary>
    public async Task<Paged<PostView>> RepliesAsync(long postId, int? page, Viewer viewer, CancellationToken ct)
    {
        await GetAsync(postId, viewer, ct);
        var (p, size, offset, fetch) = Paging.Of(page, Rules.MaxRepliesPerPage, Rules.MaxRepliesPerPage);
        var rows = await db.QueryAsync($"{await SelectAsync(ct)} WHERE p.parent_id = @postId ORDER BY p.created_at, p.id LIMIT @fetch OFFSET @offset",
            new { postId, me = viewer.Id, fetch, offset }, Mapper(viewer), ct);
        return Paging.Make(await calls.AttachAsync(rows, viewer, ct), p, size);
    }

    /// <summary>
    /// A take in a thread, or a reply. Replies are one level deep: a reply to a reply attaches to the same top-level post.
    /// </summary>
    public async Task<PostView> CreateAsync(long threadId, int authorId, string? body, long? parentId, CancellationToken ct)
    {
        var cleaned = (await text.CheckAsync(authorId, ct, new TextField(body, "The post", Rules.PostMaxLength)))[0];
        var thread = await RequireThreadAsync(threadId, ct);
        if (thread.IsHidden) throw ThreadHidden();

        long? attachTo = null;
        if (parentId is { } pid)
        {
            var parent = await db.SingleAsync("SELECT thread_id, parent_id, is_hidden FROM social.posts WHERE id = @pid", new { pid },
                r => (ThreadId: r.Get<long>("thread_id"), ParentId: r.Opt<long>("parent_id"), Hidden: r.Get<bool>("is_hidden")), ct);
            if (parent == default || parent.ThreadId != threadId)
                throw ApiProblem.BadRequest("invalid_parent", "parentId must be a post in this thread.");
            if (parent.Hidden) throw ApiProblem.Conflict("post_hidden", "You can't reply to a hidden post.");
            if (await IsRemovedAsync(parent.ParentId ?? pid, ct)) throw PostRemoved();
            attachTo = parent.ParentId ?? pid;
        }

        var written = await ledger.InSignedTransactionAsync(tx => InsertAsync(tx, threadId, attachTo, authorId, "take", cleaned, ct), ct);
        return await GetAsync(written.Id, Viewer.Of(authorId), ct);
    }

    /// <summary>
    /// Inserts a signed post in the caller's transaction (also used for opening posts and Calls): id from the sequence,
    /// ledger entry in chain thread:{id}, the row, and the thread's and parent's counters.
    /// </summary>
    public async Task<WrittenPost> InsertAsync(DbSession tx, long threadId, long? parentId, int authorId, string kind, string body, CancellationToken ct)
    {
        var id = await tx.ScalarAsync<long>("SELECT nextval('social.posts_id_seq')", null, ct);
        var at = Timestamps.Now(time);
        var entry = await ledger.AppendAsync(tx, Chains.Thread(threadId), RecordTypes.Post, id,
            Records.Post(id, threadId, parentId, authorId, kind, body, at), at, ct);
        await tx.ExecuteAsync("""
            INSERT INTO social.posts (id, thread_id, parent_id, author_id, kind, body, created_at, content_hash, signature, key_id, ledger_seq)
            VALUES (@id, @threadId, @parentId, @authorId, @kind, @body, @at, @hash, @signature, @keyId, @seq)
            """, new { id, threadId, parentId, authorId, kind, body, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
        await tx.ExecuteAsync("UPDATE social.threads SET post_count = post_count + 1, last_post_at = @at WHERE id = @threadId", new { threadId, at }, ct);
        if (parentId is not null)
        {
            await tx.ExecuteAsync("UPDATE social.posts SET reply_count = reply_count + 1 WHERE id = @parentId", new { parentId }, ct);
        }
        return new WrittenPost(id, at, entry);
    }

    /// <summary>
    /// An edit is a new signed post_revisions row; posts.body never changes. Author only, takes only, within
    /// SocialRules.EditWindowMinutes of publishing, and not in a hidden thread (review L6).
    /// </summary>
    public async Task<PostView> EditAsync(long postId, int me, string? body, CancellationToken ct)
    {
        var cleaned = (await text.CheckAsync(me, ct, new TextField(body, "The post", Rules.PostMaxLength)))[0];
        var post = await db.SingleAsync("""
            SELECT p.thread_id, p.author_id, p.kind, p.created_at, p.is_hidden, t.is_hidden AS thread_hidden
            FROM social.posts p JOIN social.threads t ON t.id = p.thread_id WHERE p.id = @postId
            """, new { postId }, r => (ThreadId: r.Get<long>("thread_id"), AuthorId: r.Get<int>("author_id"), Kind: r.Get<string>("kind"),
                CreatedAt: r.Get<DateTimeOffset>("created_at"), Hidden: r.Get<bool>("is_hidden"), ThreadHidden: r.Get<bool>("thread_hidden")), ct);
        if (post == default) throw ApiProblem.NotFound("post_not_found", "There's no post with that id.");
        if (post.AuthorId != me) throw ApiProblem.Forbidden("not_author", "Only the author can edit a post.");
        if (post.Kind != "take") throw ApiProblem.Conflict("not_editable", "A Call or a half-time switch post can never be edited.");
        if (post.ThreadHidden) throw ThreadHidden();
        if (post.Hidden) throw ApiProblem.Conflict("post_hidden", "This post has been hidden by a moderator.");
        if (await IsRemovedAsync(postId, ct)) throw PostRemoved();
        if (time.GetUtcNow() - post.CreatedAt > TimeSpan.FromMinutes(Rules.EditWindowMinutes))
            throw ApiProblem.Conflict("edit_window_closed", $"Posts can be edited for {Rules.EditWindowMinutes} minutes after posting.");

        await ledger.InSignedTransactionAsync(async tx =>
        {
            // Lock the chain before reading the revision count, so two edits can't take the same number.
            await LedgerWriter.LockChainAsync(tx, Chains.Thread(post.ThreadId), ct);
            var no = await tx.ScalarAsync<int>("SELECT revision_count FROM social.posts WHERE id = @postId FOR UPDATE", new { postId }, ct) + 1;
            var id = await tx.ScalarAsync<long>("SELECT nextval('social.post_revisions_id_seq')", null, ct);
            var at = Timestamps.Now(time);
            var entry = await ledger.AppendAsync(tx, Chains.Thread(post.ThreadId), RecordTypes.PostRevision, id,
                Records.PostRevision(id, postId, no, me, cleaned, at), at, ct);
            await tx.ExecuteAsync("""
                INSERT INTO social.post_revisions (id, post_id, revision_no, author_id, body, created_at, content_hash, signature, key_id, ledger_seq)
                VALUES (@id, @postId, @no, @me, @cleaned, @at, @hash, @signature, @keyId, @seq)
                """, new { id, postId, no, me, cleaned, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
            await tx.ExecuteAsync("UPDATE social.posts SET revision_count = @no, edited_at = @at WHERE id = @postId", new { postId, no, at }, ct);
            return id;
        }, ct);
        return await GetAsync(postId, Viewer.Of(me), ct);
    }

    /// <summary>The original (revision 0) and every edit, oldest first. Placeholders when the post or its thread is hidden.</summary>
    public async Task<IReadOnlyList<RevisionView>> RevisionsAsync(long postId, Viewer viewer, CancellationToken ct)
    {
        var original = await db.SingleAsync("""
            SELECT p.body, p.created_at, (p.is_hidden OR t.is_hidden) AS any_hidden, p.content_hash, p.key_id, p.ledger_seq
            FROM social.posts p JOIN social.threads t ON t.id = p.thread_id WHERE p.id = @postId
            """, new { postId }, r => (Body: r.Get<string>("body"), At: r.Get<DateTimeOffset>("created_at"), Hidden: r.Get<bool>("any_hidden"),
                Integrity: IntegrityView.From(r.Get<byte[]>("content_hash"), r.Get<string>("key_id"), r.Get<long>("ledger_seq"))), ct);
        if (original == default) throw ApiProblem.NotFound("post_not_found", "There's no post with that id.");
        // A removed post's text never comes back, in any revision, for anyone.
        var withheld = (original.Hidden && !viewer.IsModerator) || await IsRemovedAsync(postId, ct);
        var list = new List<RevisionView> { new(0, withheld ? null : original.Body, original.At, original.Hidden, RecordTypes.Post, postId, original.Integrity) };
        list.AddRange(await db.QueryAsync("""
            SELECT id, revision_no, body, created_at, content_hash, key_id, ledger_seq FROM social.post_revisions WHERE post_id = @postId ORDER BY revision_no
            """, new { postId }, r => new RevisionView(r.Get<int>("revision_no"), withheld ? null : r.Get<string>("body"), r.Get<DateTimeOffset>("created_at"),
                original.Hidden, RecordTypes.PostRevision, r.Get<long>("id"),
                IntegrityView.From(r.Get<byte[]>("content_hash"), r.Get<string>("key_id"), r.Get<long>("ledger_seq"))), ct));
        return list;
    }

    /// <summary>Upvote (up = true) or withdraw it. One row per person per post; the count is recomputed.</summary>
    public async Task<VoteResult> VoteAsync(long postId, int me, bool up, CancellationToken ct)
    {
        await text.EnsureCanWriteAsync(me, ct);
        var upvotes = await db.InTransactionAsync(async tx =>
        {
            // Lock the post first so concurrent votes recount in turn and the stored count is never stale.
            var post = await tx.SingleAsync("""
                SELECT p.kind, p.is_hidden, t.is_hidden AS thread_hidden FROM social.posts p JOIN social.threads t ON t.id = p.thread_id
                WHERE p.id = @postId FOR UPDATE OF p
                """, new { postId }, r => (Kind: r.Get<string>("kind"), Hidden: r.Get<bool>("is_hidden"), ThreadHidden: r.Get<bool>("thread_hidden")), ct);
            if (post == default) throw ApiProblem.NotFound("post_not_found", "There's no post with that id.");
            if (post.ThreadHidden) throw ThreadHidden();
            if (post.Hidden) throw ApiProblem.Conflict("post_hidden", "This post has been hidden by a moderator.");
            // Takes and half-time switch posts take upvotes; Calls take agree/disagree votes.
            if (post.Kind == "call") throw ApiProblem.Conflict("not_votable", "Calls take agree/disagree votes (PUT /calls/{id}/vote), not upvotes.");
            if (await IsRemovedAsync(postId, ct)) throw PostRemoved();
            await tx.ExecuteAsync("""
                INSERT INTO social.post_votes (post_id, user_id, value) VALUES (@postId, @me, @value)
                ON CONFLICT (post_id, user_id) DO UPDATE SET value = EXCLUDED.value, updated_at = now()
                """, new { postId, me, value = (short)(up ? 1 : 0) }, ct);
            return await tx.ScalarAsync<int>("""
                UPDATE social.posts SET upvotes = (SELECT count(*) FROM social.post_votes WHERE post_id = @postId AND value = 1)
                WHERE id = @postId RETURNING upvotes
                """, new { postId }, ct);
        }, ct);
        return new VoteResult(postId, upvotes, up);
    }

    public static ApiProblem ThreadHidden() => ApiProblem.Conflict("thread_hidden", "This thread has been hidden by a moderator.");

    public static ApiProblem PostRemoved() => ApiProblem.Conflict("post_removed", "The author removed this post.");

    private async Task<bool> IsRemovedAsync(long postId, CancellationToken ct) =>
        await schema.FanZoneAsync(ct)
        && await db.ScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM social.author_removals WHERE target_type = 'post' AND target_id = @postId)", new { postId }, ct);

    /// <summary>
    /// The author removes their own take (022): a signed author_remove record in the thread's chain. Nothing is deleted or
    /// rewritten; readers see "Removed by the author", replies stay. A Call can't be removed (Calls can't be withdrawn).
    /// </summary>
    public async Task<PostView> RemoveAsync(long postId, int me, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw SchemaNotReady();
        var post = await db.SingleAsync("SELECT thread_id, author_id, kind FROM social.posts WHERE id = @postId", new { postId },
            r => (ThreadId: r.Get<long>("thread_id"), AuthorId: r.Get<int>("author_id"), Kind: r.Get<string>("kind")), ct);
        if (post == default) throw ApiProblem.NotFound("post_not_found", "There's no post with that id.");
        if (post.AuthorId != me) throw ApiProblem.Forbidden("not_author", "Only the author can remove a post.");
        if (post.Kind != "take") throw ApiProblem.Conflict("not_removable", "A Call or a half-time switch can't be withdrawn or removed.");
        if (await IsRemovedAsync(postId, ct)) throw PostRemoved();
        try
        {
            await ledger.InSignedTransactionAsync(tx => AuthorRemovals.WriteAsync(tx, ledger, time, Chains.Thread(post.ThreadId), "post", postId, me, ct), ct);
        }
        catch (Npgsql.PostgresException ex) when (ex.ConstraintName == "uq_author_removals_target")
        {
            throw PostRemoved();
        }
        return await GetAsync(postId, Viewer.Of(me), ct);
    }

    public static ApiProblem SchemaNotReady() =>
        ApiProblem.Unavailable("schema_not_ready", "This needs migration 022 (Fan Zone), which isn't live yet.");

    private async Task<(long Id, bool IsHidden)> RequireThreadAsync(long threadId, CancellationToken ct)
    {
        var thread = await db.SingleAsync("SELECT id, is_hidden FROM social.threads WHERE id = @threadId", new { threadId },
            r => (Id: r.Get<long>("id"), IsHidden: r.Get<bool>("is_hidden")), ct);
        return thread == default ? throw ApiProblem.NotFound("thread_not_found", "There's no thread with that id.") : thread;
    }
}
