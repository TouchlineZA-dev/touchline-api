using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>
/// Fan Zone user basics (migration 022): removing your own words, private room management, blocking, my activity and
/// thread search. Removal never deletes or rewrites a signed record: it adds a signed author_remove record.
/// </summary>
[Collection(DbCollection.Name)]
public sealed class FanZoneTests(PostgresFixture db)
{
    private SocialApiFactory Api => db.Api;

    private async Task<(long ThreadId, long PostId)> NewThread(TestUser user, string title = "Fan Zone thread", string body = "Opening take")
    {
        var r = (await Api.PostJson("/api/v1/social/threads", new { title, body }, user.Token)).Expect(HttpStatusCode.Created);
        return (r.Body.GetProperty("thread").Long("id"), r.Body.GetProperty("firstPost").Long("id"));
    }

    private async Task<long> NewPost(long threadId, TestUser user, string body = "A take", long? parentId = null) =>
        (await Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body, parentId }, user.Token)).Expect(HttpStatusCode.Created).Body.Long("id");

    private static Task<HttpResponseMessage> Delete(SocialApiFactory api, string url, string? token) => api.ClientWithToken(token).DeleteAsync(url);

    private static async Task<Http.Result> DeleteJson(SocialApiFactory api, string url, string? token) => await Http.Read(await Delete(api, url, token));

    private static IEnumerable<JsonElement> Items(Http.Result r) => r.Expect(HttpStatusCode.OK).Body.GetProperty("items").EnumerateArray();

    // ---- Removing posts ------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task Only_the_author_removes_a_post_and_the_text_never_comes_back()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var author = await db.NewUserAsync();
        var other = await db.NewUserAsync();
        var moderator = await db.NewUserAsync(isAdmin: true);
        const string secret = "zzremovablephrase";
        var (threadId, _) = await NewThread(author);
        var postId = await NewPost(threadId, author, $"My {secret} take");
        await Api.PatchJson($"/api/v1/social/posts/{postId}", new { body = $"My {secret} take, edited" }, author.Token);
        var replyId = await NewPost(threadId, other, "A reply that stays", postId);

        Assert.Equal("not_author", (await DeleteJson(Api, $"/api/v1/social/posts/{postId}", other.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("not_author", (await DeleteJson(Api, $"/api/v1/social/posts/{postId}", moderator.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("token_missing", (await DeleteJson(Api, $"/api/v1/social/posts/{postId}", null)).Expect(HttpStatusCode.Unauthorized).Code);
        Assert.Equal("post_not_found", (await DeleteJson(Api, "/api/v1/social/posts/999999999", author.Token)).Expect(HttpStatusCode.NotFound).Code);

        var removed = (await DeleteJson(Api, $"/api/v1/social/posts/{postId}", author.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.True(removed.Bool("removed"));
        Assert.True(removed.IsNull("body"));
        Assert.Equal("post_removed", (await DeleteJson(Api, $"/api/v1/social/posts/{postId}", author.Token)).Expect(HttpStatusCode.Conflict).Code);

        // The signed rows are untouched; the removal is its own signed record in the thread's chain.
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.posts WHERE id = $1 AND body LIKE '%' || $2 || '%'", postId, secret));
        var removalId = await db.ScalarAsync<long>("SELECT id FROM social.author_removals WHERE target_type = 'post' AND target_id = $1", postId);
        var verified = (await Api.GetJson($"/api/v1/social/integrity/records/author_remove/{removalId}")).Expect(HttpStatusCode.OK).Body;
        Assert.True(verified.Bool("ok"));

        // Readers see a placeholder; moderators see that it existed and who wrote it; nobody sees the text.
        var reader = await db.NewUserAsync();
        var responses = new List<string>();
        foreach (var token in new string?[] { null, reader.Token, author.Token, moderator.Token })
        {
            var list = (await Api.GetJson($"/api/v1/social/threads/{threadId}/posts", token)).Expect(HttpStatusCode.OK);
            responses.Add(list.Body.GetRawText());
            var post = list.Body.GetProperty("items").EnumerateArray().Single(p => p.Long("id") == postId);
            Assert.True(post.Bool("removed"));
            Assert.True(post.IsNull("body"));
            Assert.Equal(token == moderator.Token, !post.IsNull("author"));
            responses.Add((await Api.GetJson($"/api/v1/social/posts/{postId}", token)).Expect(HttpStatusCode.OK).Body.GetRawText());
            responses.Add((await Api.GetJson($"/api/v1/social/posts/{postId}/revisions", token)).Body.GetRawText());
            responses.Add((await Api.GetJson($"/api/v1/social/posts/{postId}/replies", token)).Body.GetRawText());
        }
        responses.Add((await Api.GetJson("/api/v1/social/me/posts", author.Token)).Body.GetRawText());
        responses.Add((await Api.GetJson($"/api/v1/social/threads/{threadId}", reader.Token)).Body.GetRawText());
        responses.Add(verified.GetRawText());
        responses.Add((await Api.GetJson($"/api/v1/social/integrity/records/post/{postId}")).Body.GetRawText());
        Assert.All(responses, r => Assert.DoesNotContain(secret, r, StringComparison.OrdinalIgnoreCase));

        // Replies are kept.
        var replies = Items(await Api.GetJson($"/api/v1/social/posts/{postId}/replies", reader.Token)).ToList();
        Assert.Contains(replies, r => r.Long("id") == replyId && r.Str("body") == "A reply that stays");

        // A removed post can't be edited, voted on or replied to.
        Assert.Equal("post_removed", (await Api.PatchJson($"/api/v1/social/posts/{postId}", new { body = "back" }, author.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("post_removed", (await Api.PutJson($"/api/v1/social/posts/{postId}/vote", new { up = true }, reader.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("post_removed", (await Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = "x", parentId = postId }, reader.Token)).Expect(HttpStatusCode.Conflict).Code);
    }

    [SkippableFact]
    public async Task A_call_cannot_be_removed()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var user = await db.NewUserAsync();
        var call = (await Api.PostJson("/api/v1/social/calls", new { fixtureId = fixture.Id, template = "match_result", @params = new { pick = "home" }, confidence = 70 }, user.Token))
            .Expect(HttpStatusCode.Created).Body;
        Assert.Equal("not_removable", (await DeleteJson(Api, $"/api/v1/social/posts/{call.Long("postId")}", user.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM social.author_removals WHERE target_id = $1", call.Long("postId")));
    }

    [SkippableFact]
    public async Task The_database_refuses_a_removal_by_someone_else_and_any_change_to_one()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var author = await db.NewUserAsync();
        var other = await db.NewUserAsync();
        var (threadId, _) = await NewThread(author);
        var postId = await NewPost(threadId, author);
        (await DeleteJson(Api, $"/api/v1/social/posts/{postId}", author.Token)).Expect(HttpStatusCode.OK);

        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("UPDATE social.author_removals SET author_id = $1 WHERE target_id = $2", other.Id, postId));
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("DELETE FROM social.author_removals WHERE target_id = $1", postId));
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("DELETE FROM social.posts WHERE id = $1", postId));
    }

    // ---- Removing room messages ----------------------------------------------------------------------------------

    [SkippableFact]
    public async Task Only_the_author_removes_a_room_message_and_the_room_hears_without_the_text()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var author = await db.NewUserAsync();
        var listener = await db.NewUserAsync();
        var roomId = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", author.Token)).Expect(HttpStatusCode.OK).Body[0].Long("id");
        const string secret = "zzroomsecretphrase";

        await using var conn = await HubClient.ConnectAsync(Api, listener.Token);
        var events = new ConcurrentQueue<string>();
        var removedEvent = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.On<JsonElement>("message", m => events.Enqueue(m.GetRawText()));
        conn.On<JsonElement>("message_removed", m => { events.Enqueue(m.GetRawText()); removedEvent.TrySetResult(m); });
        await conn.InvokeAsync<JsonElement>("JoinRoom", roomId);

        var messageId = (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = $"Hello {secret}" }, author.Token)).Expect(HttpStatusCode.Created).Body.Long("id");
        Assert.Equal("not_author", (await DeleteJson(Api, $"/api/v1/social/rooms/{roomId}/messages/{messageId}", listener.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("message_not_found", (await DeleteJson(Api, $"/api/v1/social/rooms/{roomId}/messages/999999999", author.Token)).Expect(HttpStatusCode.NotFound).Code);

        var removed = (await DeleteJson(Api, $"/api/v1/social/rooms/{roomId}/messages/{messageId}", author.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.True(removed.Bool("removed"));
        Assert.True(removed.IsNull("body"));
        Assert.Equal("message_removed", (await DeleteJson(Api, $"/api/v1/social/rooms/{roomId}/messages/{messageId}", author.Token)).Expect(HttpStatusCode.Conflict).Code);

        var e = await removedEvent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(messageId, e.Long("messageId"));
        Assert.Equal(roomId, e.Long("roomId"));

        var history = (await Api.GetJson($"/api/v1/social/rooms/{roomId}/messages", listener.Token)).Expect(HttpStatusCode.OK).Body;
        var item = history.EnumerateArray().Single(m => m.Long("id") == messageId);
        Assert.True(item.Bool("removed"));
        Assert.True(item.IsNull("body"));
        Assert.DoesNotContain(secret, history.GetRawText(), StringComparison.OrdinalIgnoreCase);
        // Only the original message event (sent before removal) carried the text; the removal event never does.
        Assert.DoesNotContain(secret, e.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.room_messages WHERE id = $1", messageId));

        var removalId = await db.ScalarAsync<long>("SELECT id FROM social.author_removals WHERE target_type = 'room_message' AND target_id = $1", messageId);
        Assert.True((await Api.GetJson($"/api/v1/social/integrity/records/author_remove/{removalId}")).Expect(HttpStatusCode.OK).Body.Bool("ok"));
    }

    // ---- Private rooms -------------------------------------------------------------------------------------------

    private async Task<(long RoomId, string Code)> NewPrivateRoom(TestUser owner, int fixtureId, string name = "Mates")
    {
        var room = (await Api.PostJson($"/api/v1/social/fixtures/{fixtureId}/rooms", new { name }, owner.Token)).Expect(HttpStatusCode.Created).Body;
        return (room.Long("id"), room.Str("inviteCode")!);
    }

    [SkippableFact]
    public async Task Owners_rename_reset_and_close_private_rooms_and_nobody_else_can()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var owner = await db.NewUserAsync();
        var friend = await db.NewUserAsync();
        var (roomId, code) = await NewPrivateRoom(owner, fixture.Id);
        (await Api.PostJson("/api/v1/social/rooms/join", new { code }, friend.Token)).Expect(HttpStatusCode.OK);

        Assert.Equal("not_owner", (await Api.PatchJson($"/api/v1/social/rooms/{roomId}", new { name = "Mine now" }, friend.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("not_owner", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/invite-code", null, friend.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("not_owner", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/close", null, friend.Token)).Expect(HttpStatusCode.Forbidden).Code);

        var renamed = (await Api.PatchJson($"/api/v1/social/rooms/{roomId}", new { name = "  Res   watch party " }, owner.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal("Res watch party", renamed.Str("name"));
        Assert.Equal("keep_it_clean", (await Api.PatchJson($"/api/v1/social/rooms/{roomId}", new { name = PostgresFixture.SwearTerm }, owner.Token)).Expect(HttpStatusCode.BadRequest).Code);

        var reset = (await Api.PostJson($"/api/v1/social/rooms/{roomId}/invite-code", null, owner.Token)).Expect(HttpStatusCode.OK).Body;
        var newCode = reset.Str("inviteCode")!;
        Assert.NotEqual(code, newCode);
        var late = await db.NewUserAsync();
        Assert.Equal("room_not_found", (await Api.PostJson("/api/v1/social/rooms/join", new { code }, late.Token)).Expect(HttpStatusCode.NotFound).Code);
        (await Api.PostJson("/api/v1/social/rooms/join", new { code = newCode }, late.Token)).Expect(HttpStatusCode.OK);
        // The friend is still a member after the reset.
        (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "still here" }, friend.Token)).Expect(HttpStatusCode.Created);

        var members = (await Api.GetJson($"/api/v1/social/rooms/{roomId}/members", friend.Token)).Expect(HttpStatusCode.OK).Body.EnumerateArray().ToList();
        Assert.Equal(3, members.Count);
        Assert.True(members[0].Bool("isOwner"));
        Assert.Equal(owner.Id, members[0].Int("userId"));
        var stranger = await db.NewUserAsync();
        Assert.Equal("not_a_member", (await Api.GetJson($"/api/v1/social/rooms/{roomId}/members", stranger.Token)).Expect(HttpStatusCode.Forbidden).Code);

        var closed = (await Api.PostJson($"/api/v1/social/rooms/{roomId}/close", null, owner.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal("closed", closed.Str("phase"));
        Assert.False(closed.IsNull("closedAt"));
        Assert.Equal("room_closed", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "after close" }, friend.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("room_closed", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "after close" }, owner.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("room_closed", (await Api.PatchJson($"/api/v1/social/rooms/{roomId}", new { name = "Reopen" }, owner.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("room_closed", (await Api.PostJson("/api/v1/social/rooms/join", new { code = newCode }, stranger.Token)).Expect(HttpStatusCode.Conflict).Code);
        // Still readable.
        Assert.NotEmpty((await Api.GetJson($"/api/v1/social/rooms/{roomId}/messages", friend.Token)).Expect(HttpStatusCode.OK).Body.EnumerateArray());

        // The database itself refuses changes to a closed room.
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("UPDATE social.rooms SET name = 'sneaky' WHERE id = $1", roomId));
    }

    [SkippableFact]
    public async Task Public_rooms_cannot_be_changed_or_left()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var user = await db.NewUserAsync();
        var roomId = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", user.Token)).Expect(HttpStatusCode.OK).Body[0].Long("id");
        Assert.Equal("public_room", (await Api.PatchJson($"/api/v1/social/rooms/{roomId}", new { name = "Renamed" }, user.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("public_room", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/close", null, user.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("public_room", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/leave", null, user.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("public_room", (await Api.GetJson($"/api/v1/social/rooms/{roomId}/members", user.Token)).Expect(HttpStatusCode.Conflict).Code);
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("UPDATE social.rooms SET name = 'sneaky' WHERE id = $1", roomId));
    }

    [SkippableFact]
    public async Task Members_leave_and_rejoin_and_the_owner_cannot_leave()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var owner = await db.NewUserAsync();
        var friend = await db.NewUserAsync();
        var (roomId, code) = await NewPrivateRoom(owner, fixture.Id, "Leavers");
        (await Api.PostJson("/api/v1/social/rooms/join", new { code }, friend.Token)).Expect(HttpStatusCode.OK);
        Assert.Contains((await Api.GetJson("/api/v1/social/me/rooms", friend.Token)).Expect(HttpStatusCode.OK).Body.EnumerateArray(), r => r.Long("id") == roomId);

        Assert.Equal("owner_cannot_leave", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/leave", null, owner.Token)).Expect(HttpStatusCode.Conflict).Code);
        (await Api.PostJson($"/api/v1/social/rooms/{roomId}/leave", null, friend.Token)).Expect(HttpStatusCode.NoContent);
        Assert.Equal("not_a_member", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/leave", null, friend.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("not_a_member", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "gone" }, friend.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.DoesNotContain((await Api.GetJson("/api/v1/social/me/rooms", friend.Token)).Body.EnumerateArray(), r => r.Long("id") == roomId);
        Assert.Single((await Api.GetJson($"/api/v1/social/rooms/{roomId}/members", owner.Token)).Expect(HttpStatusCode.OK).Body.EnumerateArray());

        (await Api.PostJson("/api/v1/social/rooms/join", new { code }, friend.Token)).Expect(HttpStatusCode.OK);
        (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "back again" }, friend.Token)).Expect(HttpStatusCode.Created);
        Assert.Equal(2, (await Api.GetJson($"/api/v1/social/rooms/{roomId}/members", owner.Token)).Body.GetArrayLength());
    }

    // ---- Blocking ------------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task Blocking_flags_the_blocked_fans_content_for_the_blocker_only()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var me = await db.NewUserAsync();
        var them = await db.NewUserAsync();
        var bystander = await db.NewUserAsync();
        var (threadId, _) = await NewThread(me, "Block test thread");
        var theirPost = await NewPost(threadId, them, "Their take");

        Assert.Equal("cannot_block_self", (await Api.PutJson($"/api/v1/social/blocks/{me.Id}", null, me.Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("user_not_found", (await Api.PutJson("/api/v1/social/blocks/2147483000", null, me.Token)).Expect(HttpStatusCode.NotFound).Code);
        var blocked = (await Api.PutJson($"/api/v1/social/blocks/{them.Id}", null, me.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(them.Id, blocked.Int("userId"));
        (await Api.PutJson($"/api/v1/social/blocks/{them.Id}", null, me.Token)).Expect(HttpStatusCode.OK);   // idempotent

        var list = (await Api.GetJson("/api/v1/social/blocks", me.Token)).Expect(HttpStatusCode.OK).Body.EnumerateArray().ToList();
        Assert.Single(list);
        Assert.Equal(them.Username, list[0].Str("username"));
        Assert.Empty((await Api.GetJson("/api/v1/social/blocks", them.Token)).Expect(HttpStatusCode.OK).Body.EnumerateArray());   // private

        JsonElement PostIn(Http.Result r) => r.Expect(HttpStatusCode.OK).Body.GetProperty("items").EnumerateArray().Single(p => p.Long("id") == theirPost);
        var mine = PostIn(await Api.GetJson($"/api/v1/social/threads/{threadId}/posts", me.Token));
        Assert.True(mine.Bool("blockedAuthor"));
        Assert.Equal("Their take", mine.Str("body"));   // kept so "show" works
        Assert.False(PostIn(await Api.GetJson($"/api/v1/social/threads/{threadId}/posts", bystander.Token)).Bool("blockedAuthor"));
        Assert.False(PostIn(await Api.GetJson($"/api/v1/social/threads/{threadId}/posts", them.Token)).Bool("blockedAuthor"));
        Assert.False(PostIn(await Api.GetJson($"/api/v1/social/threads/{threadId}/posts")).Bool("blockedAuthor"));

        // Calls are flagged too.
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        await Api.PostJson("/api/v1/social/calls", new { fixtureId = fixture.Id, template = "match_result", @params = new { pick = "away" }, confidence = 60 }, them.Token);
        var call = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/calls", me.Token)).Expect(HttpStatusCode.OK).Body.GetProperty("items")[0];
        Assert.True(call.Bool("blockedAuthor"));

        (await Delete(Api, $"/api/v1/social/blocks/{them.Id}", me.Token)).EnsureSuccessStatusCode();
        Assert.False(PostIn(await Api.GetJson($"/api/v1/social/threads/{threadId}/posts", me.Token)).Bool("blockedAuthor"));
        Assert.Empty((await Api.GetJson("/api/v1/social/blocks", me.Token)).Body.EnumerateArray());
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("DELETE FROM social.blocks WHERE blocker_id = $1", me.Id));
    }

    [SkippableFact]
    public async Task Hub_messages_from_a_blocked_fan_arrive_flagged_only_for_the_blocker()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var blocker = await db.NewUserAsync();
        var bystander = await db.NewUserAsync();
        var sender = await db.NewUserAsync();
        var roomId = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", blocker.Token)).Expect(HttpStatusCode.OK).Body[0].Long("id");
        (await Api.PutJson($"/api/v1/social/blocks/{sender.Id}", null, blocker.Token)).Expect(HttpStatusCode.OK);

        await using var a = await HubClient.ConnectAsync(Api, blocker.Token);
        await using var b = await HubClient.ConnectAsync(Api, bystander.Token);
        var atBlocker = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var atBystander = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        a.On<JsonElement>("message", m => atBlocker.TrySetResult(m));
        b.On<JsonElement>("message", m => atBystander.TrySetResult(m));
        await a.InvokeAsync<JsonElement>("JoinRoom", roomId);
        await b.InvokeAsync<JsonElement>("JoinRoom", roomId);

        (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "From the blocked fan" }, sender.Token)).Expect(HttpStatusCode.Created);
        var x = await atBlocker.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var y = await atBystander.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(x.Bool("blockedAuthor"));
        Assert.False(y.Bool("blockedAuthor"));

        var history = (await Api.GetJson($"/api/v1/social/rooms/{roomId}/messages", blocker.Token)).Body.EnumerateArray().ToList();
        Assert.True(history.Single(m => m.GetProperty("author").Int("userId") == sender.Id).Bool("blockedAuthor"));
    }

    // ---- My activity ---------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task My_posts_replies_and_unseen_count()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var me = await db.NewUserAsync();
        var fan = await db.NewUserAsync();
        var blockedFan = await db.NewUserAsync();
        var (threadId, firstPost) = await NewThread(me, "Activity thread");
        var myReply = await NewPost(threadId, me, "My second post");

        var myPosts = Items(await Api.GetJson("/api/v1/social/me/posts", me.Token)).Select(p => p.Long("id")).ToList();
        Assert.Equal([myReply, firstPost], myPosts.Where(id => id == myReply || id == firstPost).ToList());

        var r1 = await NewPost(threadId, fan, "Reply one", firstPost);
        var r2 = await NewPost(threadId, fan, "Reply two", myReply);
        await NewPost(threadId, me, "Replying to myself", firstPost);   // my own replies don't count
        (await Api.PutJson($"/api/v1/social/blocks/{blockedFan.Id}", null, me.Token)).Expect(HttpStatusCode.OK);
        await NewPost(threadId, blockedFan, "From a blocked fan", firstPost);

        var replies = (await Api.GetJson("/api/v1/social/me/replies", me.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(2, replies.Int("unseenCount"));   // the blocked fan's reply is listed (flagged) but not counted
        var items = replies.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(3, items.Count);
        Assert.True(items[0].Bool("blockedAuthor"));
        Assert.Equal(r2, items[1].Long("id"));

        Assert.Equal(1, (await Api.PostJson("/api/v1/social/me/replies/seen", new { upToPostId = r1 }, me.Token)).Expect(HttpStatusCode.OK).Body.Int("unseenCount"));
        Assert.Equal(0, (await Api.PostJson("/api/v1/social/me/replies/seen", new { }, me.Token)).Expect(HttpStatusCode.OK).Body.Int("unseenCount"));
        // Never moves backwards.
        Assert.Equal(0, (await Api.PostJson("/api/v1/social/me/replies/seen", new { upToPostId = r1 }, me.Token)).Body.Int("unseenCount"));

        // A removed reply stops counting.
        var r3 = await NewPost(threadId, fan, "Reply three", firstPost);
        Assert.Equal(1, (await Api.GetJson("/api/v1/social/me/replies", me.Token)).Body.Int("unseenCount"));
        (await DeleteJson(Api, $"/api/v1/social/posts/{r3}", fan.Token)).Expect(HttpStatusCode.OK);
        Assert.Equal(0, (await Api.GetJson("/api/v1/social/me/replies", me.Token)).Body.Int("unseenCount"));

        Assert.Equal("token_missing", (await Api.GetJson("/api/v1/social/me/replies")).Expect(HttpStatusCode.Unauthorized).Code);
    }

    [SkippableFact]
    public async Task My_calls_are_listed()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var me = await db.NewUserAsync();
        var call = (await Api.PostJson("/api/v1/social/calls", new { fixtureId = fixture.Id, template = "match_result", @params = new { pick = "draw" }, confidence = 55 }, me.Token))
            .Expect(HttpStatusCode.Created).Body;
        var mine = Items(await Api.GetJson("/api/v1/social/me/calls", me.Token)).ToList();
        Assert.Single(mine);
        Assert.Equal(call.Long("id"), mine[0].Long("id"));
        Assert.Single(Items(await Api.GetJson("/api/v1/social/me/calls?status=open", me.Token)));
        Assert.Empty(Items(await Api.GetJson("/api/v1/social/me/calls?status=won", me.Token)));
    }

    // ---- Thread search -------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task Threads_are_searched_by_title_case_insensitively()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var tag = "zq" + Guid.NewGuid().ToString("N")[..8];
        var (a, _) = await NewThread(user, $"Best {tag} keeper");
        var (b, _) = await NewThread(user, $"{tag.ToUpperInvariant()} transfer talk");
        await NewThread(user, "Unrelated thread");

        var found = Items(await Api.GetJson($"/api/v1/social/threads?q={tag.ToUpperInvariant()}")).Select(t => t.Long("id")).ToList();
        Assert.Equal(2, found.Count);
        Assert.Contains(a, found);
        Assert.Contains(b, found);

        var page = (await Api.GetJson($"/api/v1/social/threads?q={tag}&pageSize=1")).Expect(HttpStatusCode.OK).Body;
        Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.True(page.Bool("hasMore"));

        Assert.Equal("invalid_request", (await Api.GetJson("/api/v1/social/threads?q=a")).Expect(HttpStatusCode.BadRequest).Code);
        // LIKE wildcards are matched literally.
        Assert.Empty(Items(await Api.GetJson($"/api/v1/social/threads?q={tag}%25%25")));
        Assert.Empty(Items(await Api.GetJson("/api/v1/social/threads?q=zz__zz")));
    }
}
