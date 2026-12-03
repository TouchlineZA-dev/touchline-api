using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Touchline.Api.Social.Services;
using Touchline.Social.Core.Integrity;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>Threads and posts end to end: real pipeline, real tokens, social_api_user on a throwaway database.</summary>
[Collection(DbCollection.Name)]
public sealed class ThreadsAndPostsTests(PostgresFixture db)
{
    private SocialApiFactory Api => db.Api;

    private async Task<(long ThreadId, long PostId)> NewOpenThread(TestUser user, string title = "Who wins the league?", string body = "Sundowns again, surely")
    {
        var r = (await Api.PostJson("/api/v1/social/threads", new { title, body }, user.Token)).Expect(HttpStatusCode.Created);
        return (r.Body.GetProperty("thread").Long("id"), r.Body.GetProperty("firstPost").Long("id"));
    }

    private async Task<long> NewPost(long threadId, TestUser user, string body = "A take", long? parentId = null) =>
        (await Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body, parentId }, user.Token)).Expect(HttpStatusCode.Created).Body.Long("id");

    [SkippableFact]
    public async Task Open_thread_is_created_with_its_first_post_and_listed()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var r = (await Api.PostJson("/api/v1/social/threads", new { title = "  Best  keeper\nin the PSL ", body = "Williams, no contest" }, user.Token))
            .Expect(HttpStatusCode.Created);
        var thread = r.Body.GetProperty("thread");
        var first = r.Body.GetProperty("firstPost");
        Assert.Equal("open", thread.Str("kind"));
        Assert.Equal("Best keeper in the PSL", thread.Str("title"));
        Assert.Equal(user.Id, thread.GetProperty("createdBy").Int("userId"));
        Assert.Equal(1, thread.Int("postCount"));
        Assert.Equal("Williams, no contest", first.Str("body"));
        Assert.Equal(user.Username, first.GetProperty("author").Str("username"));
        Assert.Matches("^[0-9a-f]{64}$", first.GetProperty("integrity").Str("contentHash"));

        var list = (await Api.GetJson("/api/v1/social/threads?kind=open&pageSize=50")).Expect(HttpStatusCode.OK);
        Assert.Contains(list.Body.GetProperty("items").EnumerateArray(), t => t.Long("id") == thread.Long("id"));
        (await Api.GetJson($"/api/v1/social/threads/{thread.Long("id")}")).Expect(HttpStatusCode.OK);
    }

    [SkippableFact]
    public async Task Writes_need_a_token_and_a_profile()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        Assert.Equal("token_missing", (await Api.PostJson("/api/v1/social/threads", new { title = "t", body = "b" })).Expect(HttpStatusCode.Unauthorized).Code);
        var stranger = db.Tokens.Create(Guid.NewGuid(), "new@example.invalid");
        Assert.Equal("profile_required", (await Api.PostJson("/api/v1/social/threads", new { title = "t", body = "b" }, stranger)).Expect(HttpStatusCode.Forbidden).Code);
    }

    [SkippableFact]
    public async Task The_author_always_comes_from_the_token()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var me = await db.NewUserAsync();
        var other = await db.NewUserAsync();
        var (threadId, _) = await NewOpenThread(me);
        var r = (await Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = "Mine", authorId = other.Id, author_id = other.Id }, me.Token))
            .Expect(HttpStatusCode.Created);
        Assert.Equal(me.Id, r.Body.GetProperty("author").Int("userId"));
        Assert.Equal(me.Id, await db.ScalarAsync<int>("SELECT author_id FROM social.posts WHERE id = $1", r.Body.Long("id")));
    }

    [SkippableFact]
    public async Task Match_team_and_player_threads_are_created_once_with_football_names()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(2), home: "Kaizer Chiefs", away: "Orlando Pirates");
        var visitor = await db.VisitorAsync();
        var first = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/thread", visitor)).Expect(HttpStatusCode.OK).Body;
        var second = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/thread")).Expect(HttpStatusCode.OK).Body;   // anonymous reads the existing thread
        Assert.Equal("Kaizer Chiefs v Orlando Pirates", first.Str("title"));
        Assert.Equal("match", first.Str("kind"));
        Assert.True(first.IsNull("createdBy"));
        Assert.Equal(first.Long("id"), second.Long("id"));

        var team = (await Api.GetJson($"/api/v1/social/teams/{fixture.HomeTeamId}/thread", visitor)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal("Kaizer Chiefs", team.Str("title"));

        var playerId = await db.ScalarAsync<int>("INSERT INTO football.players (sportmonks_player_id, display_name) VALUES ($1, 'Itumeleng Khune') RETURNING id", PostgresFixture.Next());
        Assert.Equal("Itumeleng Khune", (await Api.GetJson($"/api/v1/social/players/{playerId}/thread", visitor)).Expect(HttpStatusCode.OK).Body.Str("title"));

        Assert.Equal("fixture_not_found", (await Api.GetJson("/api/v1/social/fixtures/2147483000/thread")).Expect(HttpStatusCode.NotFound).Code);
        Assert.Equal("team_not_found", (await Api.GetJson("/api/v1/social/teams/2147483000/thread")).Expect(HttpStatusCode.NotFound).Code);
        Assert.Equal("player_not_found", (await Api.GetJson("/api/v1/social/players/2147483000/thread")).Expect(HttpStatusCode.NotFound).Code);

        // The team filter finds the team's thread and its fixtures' match threads.
        var byTeam = (await Api.GetJson($"/api/v1/social/threads?teamId={fixture.HomeTeamId}")).Expect(HttpStatusCode.OK).Body.GetProperty("items");
        Assert.Equal(2, byTeam.GetArrayLength());
    }

    [SkippableFact]
    public async Task Get_or_create_is_safe_when_called_at_the_same_time()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(3));
        var visitor = await db.VisitorAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/thread", visitor))));
        Assert.All(results, r => r.Expect(HttpStatusCode.OK));
        Assert.Single(results.Select(r => r.Body.Long("id")).Distinct());
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.threads WHERE kind = 'match' AND fixture_id = $1", fixture.Id));
        Assert.Equal(1L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM social.ledger l JOIN social.threads t ON t.ledger_seq = l.seq WHERE t.fixture_id = $1", fixture.Id));
    }

    [SkippableFact]
    public async Task Replies_are_one_level_deep_and_counters_update()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var a = await db.NewUserAsync();
        var b = await db.NewUserAsync();
        var (threadId, firstId) = await NewOpenThread(a);
        var reply = await NewPost(threadId, b, "Disagree", firstId);
        var replyToReply = await NewPost(threadId, a, "Why?", reply);

        Assert.Equal(firstId, await db.ScalarAsync<long>("SELECT parent_id FROM social.posts WHERE id = $1", replyToReply));
        var thread = (await Api.GetJson($"/api/v1/social/threads/{threadId}")).Body;
        Assert.Equal(3, thread.Int("postCount"));

        var posts = (await Api.GetJson($"/api/v1/social/threads/{threadId}/posts")).Expect(HttpStatusCode.OK).Body.GetProperty("items");
        var top = Assert.Single(posts.EnumerateArray());
        Assert.Equal(firstId, top.Long("id"));
        Assert.Equal(2, top.Int("replyCount"));

        var replies = (await Api.GetJson($"/api/v1/social/posts/{firstId}/replies")).Expect(HttpStatusCode.OK).Body.GetProperty("items");
        Assert.Equal([reply, replyToReply], replies.EnumerateArray().Select(p => p.Long("id")));

        var otherThread = (await NewOpenThread(b)).ThreadId;
        Assert.Equal("invalid_parent", (await Api.PostJson($"/api/v1/social/threads/{otherThread}/posts", new { body = "x", parentId = firstId }, a.Token))
            .Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("thread_not_found", (await Api.PostJson("/api/v1/social/threads/999999999/posts", new { body = "x" }, a.Token)).Expect(HttpStatusCode.NotFound).Code);
    }

    [SkippableFact]
    public async Task Text_is_cleaned_checked_and_word_filtered()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var (threadId, _) = await NewOpenThread(user);

        var id = await NewPost(threadId, user, "  Great​ goal\r\n ");
        Assert.Equal("Great goal", await db.ScalarAsync<string>("SELECT body FROM social.posts WHERE id = $1", id));

        Assert.Equal("invalid_text", (await Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = " ​ " }, user.Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("invalid_text", (await Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = new string('a', 4001) }, user.Token)).Expect(HttpStatusCode.BadRequest).Code);
        var blocked = (await Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = $"what a ZZ5LURT3ST" }, user.Token)).Expect(HttpStatusCode.BadRequest);
        Assert.Equal("blocked_content", blocked.Code);
        Assert.DoesNotContain(PostgresFixture.BlockedTerm, blocked.Body.ToString(), StringComparison.OrdinalIgnoreCase);
        // A hate term is a strike (24-hour mute), so the title check uses another fan.
        var other = await db.NewUserAsync();
        Assert.Equal("blocked_content", (await Api.PostJson("/api/v1/social/threads", new { title = "zzslurtest", body = "fine" }, other.Token)).Expect(HttpStatusCode.BadRequest).Code);
    }

    [SkippableFact]
    public async Task Edits_are_signed_revisions_and_the_original_never_changes()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var (threadId, postId) = await NewOpenThread(user, body: "Chiefs by two");

        var edited = (await Api.PatchJson($"/api/v1/social/posts/{postId}", new { body = "Chiefs by three" }, user.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal("Chiefs by three", edited.Str("body"));
        Assert.Equal(1, edited.Int("revisionCount"));
        Assert.False(edited.IsNull("editedAt"));
        Assert.Equal("Chiefs by two", await db.ScalarAsync<string>("SELECT body FROM social.posts WHERE id = $1", postId));

        (await Api.PatchJson($"/api/v1/social/posts/{postId}", new { body = "Chiefs by four" }, user.Token)).Expect(HttpStatusCode.OK);
        var revisions = (await Api.GetJson($"/api/v1/social/posts/{postId}/revisions")).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(["Chiefs by two", "Chiefs by three", "Chiefs by four"], revisions.EnumerateArray().Select(r => r.Str("body")));
        Assert.Equal([0, 1, 2], revisions.EnumerateArray().Select(r => r.Int("revisionNo")));

        // Every revision is in the thread's chain and the chain verifies.
        var keys = Api.Services.GetRequiredService<IntegrityKeys>();
        var chain = await Api.Services.GetRequiredService<LedgerReader>().ChainAsync(Chains.Thread(threadId));
        Assert.Equal(["post", "post_revision", "post_revision"], chain.Select(e => e.RecordType));
        Assert.True(ChainVerifier.Verify(Chains.Thread(threadId), chain, keys.Signing).Ok);
    }

    [SkippableFact]
    public async Task Only_the_author_can_edit_and_only_within_the_window()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var author = await db.NewUserAsync();
        var other = await db.NewUserAsync();
        var (_, postId) = await NewOpenThread(author);
        Assert.Equal("not_author", (await Api.PatchJson($"/api/v1/social/posts/{postId}", new { body = "hijacked" }, other.Token)).Expect(HttpStatusCode.Forbidden).Code);

        var noWindow = db.CreateApi(settings: new Dictionary<string, string?> { ["Social:EditWindowMinutes"] = "0" });
        Assert.Equal("edit_window_closed", (await noWindow.PatchJson($"/api/v1/social/posts/{postId}", new { body = "late" }, author.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM social.post_revisions WHERE post_id = $1", postId));
        Assert.Equal("post_not_found", (await Api.PatchJson("/api/v1/social/posts/999999999", new { body = "x" }, author.Token)).Expect(HttpStatusCode.NotFound).Code);
    }

    [SkippableFact]
    public async Task Hidden_content_is_a_placeholder_that_keeps_the_threads_shape()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var a = await db.NewUserAsync();
        var b = await db.NewUserAsync();
        var (threadId, firstId) = await NewOpenThread(a);
        var reply = await NewPost(threadId, b, "rude reply", firstId);
        await db.ExecAsync("UPDATE social.posts SET is_hidden = true, hidden_reason = 'test' WHERE id = $1", reply);

        var replies = (await Api.GetJson($"/api/v1/social/posts/{firstId}/replies")).Body.GetProperty("items");
        var hidden = Assert.Single(replies.EnumerateArray());
        Assert.True(hidden.Bool("isHidden"));
        Assert.True(hidden.IsNull("body"));
        Assert.True(hidden.IsNull("author"));
        Assert.Equal(reply, hidden.Long("id"));
        Assert.All((await Api.GetJson($"/api/v1/social/posts/{reply}/revisions")).Body.EnumerateArray(), r => Assert.True(r.IsNull("body")));

        Assert.Equal("post_hidden", (await Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = "x", parentId = reply }, a.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("post_hidden", (await Api.PutJson($"/api/v1/social/posts/{reply}/vote", new { up = true }, a.Token)).Expect(HttpStatusCode.Conflict).Code);

        await db.ExecAsync("UPDATE social.threads SET is_hidden = true WHERE id = $1", threadId);
        var thread = (await Api.GetJson($"/api/v1/social/threads/{threadId}")).Expect(HttpStatusCode.OK).Body;
        Assert.True(thread.Bool("isHidden"));
        Assert.True(thread.IsNull("title"));
        Assert.DoesNotContain((await Api.GetJson("/api/v1/social/threads?kind=open&pageSize=50")).Body.GetProperty("items").EnumerateArray(), t => t.Long("id") == threadId);
        Assert.Equal("thread_hidden", (await Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = "x" }, a.Token)).Expect(HttpStatusCode.Conflict).Code);
    }

    [SkippableFact]
    public async Task A_posts_stored_hash_recomputes_from_its_row()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var (threadId, postId) = await NewOpenThread(user, body: "Bafana to qualify ⚽ — easily");
        await Api.PatchJson($"/api/v1/social/posts/{postId}", new { body = "Bafana to qualify, just" }, user.Token);

        await using var conn = new Npgsql.NpgsqlConnection(db.Db.AdminConnectionString);
        await conn.OpenAsync();
        await using (var cmd = new Npgsql.NpgsqlCommand("""
            SELECT p.id, p.thread_id, p.parent_id, p.author_id, p.kind, p.body, p.created_at, p.content_hash, l.content_hash AS ledger_hash
            FROM social.posts p JOIN social.ledger l ON l.seq = p.ledger_seq WHERE p.id = $1
            """, conn))
        {
            cmd.Parameters.Add(new Npgsql.NpgsqlParameter { Value = postId });
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            var record = Records.Post(r.GetInt64(0), r.GetInt64(1), r.IsDBNull(2) ? null : r.GetInt64(2), r.GetInt32(3), r.GetString(4), r.GetString(5),
                r.GetFieldValue<DateTimeOffset>(6));
            Assert.Equal((byte[])r["content_hash"], record.Hash());
            Assert.Equal((byte[])r["ledger_hash"], record.Hash());
        }
        await using (var cmd = new Npgsql.NpgsqlCommand("""
            SELECT pr.id, pr.post_id, pr.revision_no, pr.author_id, pr.body, pr.created_at, pr.content_hash FROM social.post_revisions pr WHERE pr.post_id = $1
            """, conn))
        {
            cmd.Parameters.Add(new Npgsql.NpgsqlParameter { Value = postId });
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            var record = Records.PostRevision(r.GetInt64(0), r.GetInt64(1), r.GetInt32(2), r.GetInt32(3), r.GetString(4), r.GetFieldValue<DateTimeOffset>(5));
            Assert.Equal((byte[])r["content_hash"], record.Hash());
        }
        var thread = await db.ScalarAsync<long>("SELECT ledger_seq FROM social.threads WHERE id = $1", threadId);
        Assert.Equal("threads", await db.ScalarAsync<string>("SELECT chain FROM social.ledger WHERE seq = $1", thread));
    }

    [SkippableFact]
    public async Task Upvotes_are_one_per_person_and_can_be_withdrawn()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var author = await db.NewUserAsync();
        var fan = await db.NewUserAsync();
        var fan2 = await db.NewUserAsync();
        var (_, postId) = await NewOpenThread(author);

        Assert.Equal(1, (await Api.PutJson($"/api/v1/social/posts/{postId}/vote", new { up = true }, fan.Token)).Expect(HttpStatusCode.OK).Body.Int("upvotes"));
        Assert.Equal(1, (await Api.PutJson($"/api/v1/social/posts/{postId}/vote", new { up = true }, fan.Token)).Body.Int("upvotes"));
        Assert.Equal(2, (await Api.PutJson($"/api/v1/social/posts/{postId}/vote", new { up = true }, fan2.Token)).Body.Int("upvotes"));
        Assert.True((await Api.GetJson($"/api/v1/social/posts/{postId}", fan.Token)).Body.Bool("upvotedByMe"));
        Assert.True((await Api.GetJson($"/api/v1/social/posts/{postId}")).Body.IsNull("upvotedByMe"));
        Assert.Equal(1, (await Api.PutJson($"/api/v1/social/posts/{postId}/vote", new { up = false }, fan.Token)).Body.Int("upvotes"));
        Assert.False((await Api.GetJson($"/api/v1/social/posts/{postId}", fan.Token)).Body.Bool("upvotedByMe"));
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.post_votes WHERE post_id = $1 AND user_id = $2", postId, fan.Id));

        Assert.Equal("invalid_request", (await Api.PutJson($"/api/v1/social/posts/{postId}/vote", new { }, fan.Token)).Expect(HttpStatusCode.BadRequest).Code);
    }

    [SkippableFact]
    public async Task Top_sort_orders_by_upvotes()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var author = await db.NewUserAsync();
        var (threadId, first) = await NewOpenThread(author);
        var second = await NewPost(threadId, author, "second");
        await Api.PutJson($"/api/v1/social/posts/{first}/vote", new { up = true }, (await db.NewUserAsync()).Token);
        var top = (await Api.GetJson($"/api/v1/social/threads/{threadId}/posts?sort=top")).Body.GetProperty("items");
        Assert.Equal([first, second], top.EnumerateArray().Select(p => p.Long("id")));
        var newest = (await Api.GetJson($"/api/v1/social/threads/{threadId}/posts?sort=new")).Body.GetProperty("items");
        Assert.Equal([second, first], newest.EnumerateArray().Select(p => p.Long("id")));
        Assert.Equal("invalid_request", (await Api.GetJson($"/api/v1/social/threads/{threadId}/posts?sort=hot")).Expect(HttpStatusCode.BadRequest).Code);
    }

    [SkippableFact]
    public async Task Posting_and_thread_creation_are_rate_limited_per_user()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var (threadId, _) = await NewOpenThread(user);
        await NewOpenThread(user);
        await NewOpenThread(user);
        Assert.Equal("rate_limited", (await Api.PostJson("/api/v1/social/threads", new { title = "4th", body = "b" }, user.Token)).Expect(HttpStatusCode.TooManyRequests).Code);

        for (var i = 0; i < 10; i++) await NewPost(threadId, user, $"post {i}");
        Assert.Equal("rate_limited", (await Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = "11th" }, user.Token)).Expect(HttpStatusCode.TooManyRequests).Code);
        // Another user isn't affected.
        await NewPost(threadId, await db.NewUserAsync(), "fresh user");
    }
}
