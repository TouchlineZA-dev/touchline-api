using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Touchline.Api.Social.Hubs;
using Touchline.Api.Social.Services;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>
/// Sprint 8 regression tests against a real database, one or more per review finding (docs/audits/review-2026-11-28.md).
/// Each fails on the code before the fix.
/// </summary>
[Collection(DbCollection.Name)]
public sealed class HardeningDbTests(PostgresFixture db)
{
    private SocialApiFactory Api => db.Api;

    private async Task<(long ThreadId, long PostId)> NewThread(TestUser user, string body = "A take")
    {
        var r = (await Api.PostJson("/api/v1/social/threads", new { title = "Hardening", body }, user.Token)).Expect(HttpStatusCode.Created).Body;
        return (r.GetProperty("thread").Long("id"), r.GetProperty("firstPost").Long("id"));
    }

    private async Task<long> NewCall(TestUser user, int fixtureId, string template = "match_result", object? parameters = null, int confidence = 80) =>
        (await Api.PostJson("/api/v1/social/calls", new { fixtureId, template, @params = parameters ?? new { pick = "home" }, confidence }, user.Token))
            .Expect(HttpStatusCode.Created).Body.Long("id");

    private async Task Vote(long callId, TestUser user, string side) =>
        (await Api.PutJson($"/api/v1/social/calls/{callId}/vote", new { side }, user.Token)).Expect(HttpStatusCode.OK);

    private async Task<Http.Result> ResolveNow(SocialApiFactory? api = null) =>
        await (api ?? Api).PostJson("/api/v1/social/admin/resolve-now", null, (await db.NewUserAsync(isAdmin: true)).Token);

    private async Task OwnerExec(string sql, params object?[] args) => await db.ExecAsync(sql, args);

    // ---- M1: hiding a thread or room hides everything in it ----------------------------------------------------------

    [SkippableFact]
    public async Task M1_a_hidden_thread_hides_its_posts_replies_and_revisions_from_everyone_but_moderators()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var author = await db.NewUserAsync();
        var replier = await db.NewUserAsync();
        var moderator = await db.NewUserAsync(isAdmin: true);
        var (threadId, postId) = await NewThread(author, "My phone number is 082 123 4567");
        var replyId = (await Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = "Reply", parentId = postId }, replier.Token)).Body.Long("id");
        await Api.PatchJson($"/api/v1/social/posts/{postId}", new { body = "My number: 082 123 4567" }, author.Token);

        (await Api.PostJson($"/api/v1/social/mod/thread/{threadId}/hide", new { reason = "personal_info" }, moderator.Token)).Expect(HttpStatusCode.OK);

        var top = (await Api.GetJson($"/api/v1/social/threads/{threadId}/posts")).Expect(HttpStatusCode.OK).Body.GetProperty("items")[0];
        Assert.True(top.Bool("isHidden"));
        Assert.True(top.IsNull("body"));
        Assert.True(top.IsNull("author"));
        Assert.True((await Api.GetJson($"/api/v1/social/posts/{postId}")).Body.IsNull("body"));
        Assert.True((await Api.GetJson($"/api/v1/social/posts/{postId}/replies")).Body.GetProperty("items")[0].IsNull("body"));
        Assert.All((await Api.GetJson($"/api/v1/social/posts/{postId}/revisions")).Body.EnumerateArray(), r => Assert.True(r.IsNull("body")));
        Assert.DoesNotContain("082", (await Api.GetJson($"/api/v1/social/threads/{threadId}/posts", replier.Token)).Body.ToString());

        // Moderators still see what was hidden (marked isHidden), to review it.
        var asMod = (await Api.GetJson($"/api/v1/social/posts/{postId}", moderator.Token)).Body;
        Assert.True(asMod.Bool("isHidden"));
        Assert.Contains("082", asMod.Str("body"));
        Assert.Equal("Reply", (await Api.GetJson($"/api/v1/social/posts/{replyId}", moderator.Token)).Body.Str("body"));
        Assert.NotNull((await Api.GetJson($"/api/v1/social/threads/{threadId}", moderator.Token)).Body.Str("title"));

        // L6: nothing more goes into a hidden thread.
        Assert.Equal("thread_hidden", (await Api.PatchJson($"/api/v1/social/posts/{postId}", new { body = "edit" }, author.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("thread_hidden", (await Api.PutJson($"/api/v1/social/posts/{replyId}/vote", new { up = true }, author.Token)).Expect(HttpStatusCode.Conflict).Code);
    }

    [SkippableFact]
    public async Task M1_a_hidden_room_hides_its_messages_refuses_joins_and_empties_its_live_group()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var roomId = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", await db.VisitorAsync())).Body[0].Long("id");
        var fan = await db.NewUserAsync();
        var watcher = await db.NewUserAsync();
        var moderator = await db.NewUserAsync(isAdmin: true);
        await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "My address is 12 Vilakazi St" }, fan.Token);

        await using var connection = await HubClient.ConnectAsync(Api, watcher.Token);
        var hiddenEvent = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = new List<string>();
        connection.On<JsonElement>("room_hidden", e => hiddenEvent.TrySetResult(e));
        connection.On<JsonElement>("message", m => { lock (messages) messages.Add(m.Str("body")!); });
        await connection.InvokeAsync<JsonElement>("JoinRoom", roomId);

        (await Api.PostJson($"/api/v1/social/mod/room/{roomId}/hide", new { reason = "doxxing" }, moderator.Token)).Expect(HttpStatusCode.OK);
        Assert.Equal(roomId, (await hiddenEvent.Task.WaitAsync(TimeSpan.FromSeconds(10))).Long("roomId"));

        var history = (await Api.GetJson($"/api/v1/social/rooms/{roomId}/messages")).Body;
        Assert.All(history.EnumerateArray(), m => Assert.True(m.IsNull("body")));
        Assert.DoesNotContain("Vilakazi", history.ToString());
        Assert.Contains("Vilakazi", (await Api.GetJson($"/api/v1/social/rooms/{roomId}/messages", moderator.Token)).Body.ToString());

        await using var late = await HubClient.ConnectAsync(Api, (await db.NewUserAsync()).Token);
        var refused = await Assert.ThrowsAsync<HubException>(() => late.InvokeAsync<JsonElement>("JoinRoom", roomId));
        Assert.Equal("room_hidden", HubClient.Code(refused));

        // The watcher was taken out of the group: after the room is reopened, it no longer gets its messages until it rejoins.
        (await Api.PostJson($"/api/v1/social/mod/room/{roomId}/unhide", new { reason = "resolved" }, moderator.Token)).Expect(HttpStatusCode.OK);
        await using var rejoined = await HubClient.ConnectAsync(Api, (await db.NewUserAsync()).Token);
        var arrived = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        rejoined.On<JsonElement>("message", m => arrived.TrySetResult(m));
        await rejoined.InvokeAsync<JsonElement>("JoinRoom", roomId);
        await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "after reopening" }, fan.Token);
        Assert.Equal("after reopening", (await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10))).Str("body"));
        await Task.Delay(500);
        lock (messages) Assert.DoesNotContain("after reopening", messages);
    }

    // ---- M2: locks follow the fixture's real kickoff ------------------------------------------------------------------

    [SkippableFact]
    public async Task M2_votes_lock_when_the_kickoff_is_brought_forward_and_live_fixtures_take_no_calls()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var callId = await NewCall(await db.NewUserAsync(), fixture.Id);
        await OwnerExec("UPDATE football.fixtures SET starting_at = now() - interval '5 minutes', state_id = 2 WHERE id = $1", fixture.Id);
        Assert.Equal("call_locked", (await Api.PutJson($"/api/v1/social/calls/{callId}/vote", new { side = "agree" }, (await db.NewUserAsync()).Token))
            .Expect(HttpStatusCode.Conflict).Code);

        // Stale kickoff time, but the sync says the match is already under way.
        var stale = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1), state: 2);
        Assert.Equal("call_locked", (await Api.PostJson("/api/v1/social/calls", new { fixtureId = stale.Id, template = "btts", @params = new { pick = "yes" }, confidence = 60 },
            (await db.NewUserAsync()).Token)).Expect(HttpStatusCode.Conflict).Code);
    }

    [SkippableFact]
    public async Task M2_M3_votes_after_the_real_kickoff_are_left_out_and_the_signed_resolution_verifies()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var callId = await NewCall(await db.NewUserAsync(), fixture.Id, confidence: 80);
        await Vote(callId, await db.NewUserAsync(), "disagree");
        // The real kickoff turns out to have been a minute ago (before that vote); the match ends 2-1.
        await OwnerExec("UPDATE football.fixtures SET starting_at = now() - interval '1 minute', state_id = 5, home_score = 2, away_score = 1 WHERE id = $1", fixture.Id);

        (await ResolveNow()).Expect(HttpStatusCode.OK);
        var call = (await Api.GetJson($"/api/v1/social/calls/{callId}")).Expect(HttpStatusCode.OK).Body;
        Assert.Equal("won", call.Str("status"));
        Assert.Equal(8.00m, call.GetProperty("points").GetDecimal());   // 10 x (1 + 0) x 0.80: the late vote doesn't count
        Assert.Equal((0, 0, 1), (call.Int("agreeCount"), call.Int("disagreeCount"), call.Int("lateVotes")));

        var resolutionId = await db.ScalarAsync<long>("SELECT resolution_id FROM social.calls WHERE id = $1", callId);
        var verification = (await Api.GetJson($"/api/v1/social/integrity/records/call_resolution/{resolutionId}")).Expect(HttpStatusCode.OK).Body;
        Assert.True(verification.Bool("ok"), verification.ToString());
        Assert.StartsWith("thread:", verification.Str("chain"));
    }

    // ---- M3: only signed resolutions count; invalid votes aren't counted ----------------------------------------------

    [SkippableFact]
    public async Task M3_a_resolution_written_straight_into_the_database_is_ignored()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var club = await db.NewTeamAsync("Forgers FC " + PostgresFixture.Next());
        var cheat = await db.NewUserAsync(favouriteClubId: club);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var callId = await NewCall(cheat, fixture.Id);
        await OwnerExec($"""
            ALTER TABLE social.calls DISABLE TRIGGER trg_guard;
            UPDATE social.calls SET status = 'won', resolved_at = now(), points = 20.00, agree_count = 0, disagree_count = 0, outcome_detail = 'final_score 1-0'
            WHERE id = {callId};
            ALTER TABLE social.calls ENABLE TRIGGER trg_guard;
            """);
        var call = (await Api.GetJson($"/api/v1/social/calls/{callId}")).Body;
        Assert.Equal("open", call.Str("status"));
        Assert.True(call.IsNull("points"));
        Assert.Empty((await Api.GetJson($"/api/v1/social/leaderboard?period=week&clubId={club}")).Body.GetProperty("items").EnumerateArray());
        Assert.Equal(0m, (await Api.GetJson($"/api/v1/social/users/{cheat.Id}/reputation")).Body.GetProperty("allTime").GetProperty("score").GetDecimal());
    }

    [SkippableFact]
    public async Task M3_a_vote_whose_record_doesnt_verify_isnt_counted()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var callId = await NewCall(await db.NewUserAsync(), fixture.Id, confidence: 50);
        await Vote(callId, await db.NewUserAsync(), "agree");
        var tampered = await db.NewUserAsync();
        await Vote(callId, tampered, "agree");
        // Someone with owner access flips a vote to inflate the disagree share.
        await OwnerExec($"""
            ALTER TABLE social.call_votes DISABLE TRIGGER trg_no_update;
            UPDATE social.call_votes SET side = 'disagree' WHERE call_id = {callId} AND user_id = {tampered.Id};
            ALTER TABLE social.call_votes ENABLE TRIGGER trg_no_update;
            """);
        await Task.Delay(1100);
        await OwnerExec("UPDATE football.fixtures SET starting_at = now() - interval '500 milliseconds', state_id = 5, home_score = 1, away_score = 0 WHERE id = $1", fixture.Id);

        (await ResolveNow()).Expect(HttpStatusCode.OK);
        var call = (await Api.GetJson($"/api/v1/social/calls/{callId}")).Body;
        Assert.Equal("won", call.Str("status"));
        Assert.Equal((1, 0, 1), (call.Int("agreeCount"), call.Int("disagreeCount"), call.Int("invalidVotes")));
        Assert.Equal(5.00m, call.GetProperty("points").GetDecimal());   // the flipped vote would have made it 7.50
    }

    // ---- M4: nothing blocks the queue ---------------------------------------------------------------------------------

    [SkippableFact]
    public async Task M4_pending_poisoned_and_tampered_calls_dont_block_resolution()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var api = db.CreateApi(settings: new Dictionary<string, string?> { ["Social:Resolution:BatchSize"] = "2" });
        var pendingFixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var finishedFixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(2));
        for (var i = 0; i < 3; i++) await NewCall(await db.NewUserAsync(), pendingFixture.Id);   // earliest locks_at: page 1 and 2
        var poisoned = await NewCall(await db.NewUserAsync(), finishedFixture.Id);
        var tampered = await NewCall(await db.NewUserAsync(), finishedFixture.Id);
        var good = await NewCall(await db.NewUserAsync(), finishedFixture.Id);
        await OwnerExec($"""
            ALTER TABLE social.calls DISABLE TRIGGER trg_guard;
            UPDATE social.calls SET params = '{"{}"}' WHERE id = {poisoned};
            UPDATE social.calls SET confidence = 100 WHERE id = {tampered};
            ALTER TABLE social.calls ENABLE TRIGGER trg_guard;
            """);
        // Both kickoffs have passed; the first match has no result yet, the second finished 1-0.
        await OwnerExec("UPDATE football.fixtures SET starting_at = now() - interval '2 hours' WHERE id = $1", pendingFixture.Id);
        await OwnerExec("UPDATE football.fixtures SET starting_at = now() - interval '1 hour', state_id = 5, home_score = 1, away_score = 0 WHERE id = $1", finishedFixture.Id);

        var pass = (await ResolveNow(api)).Expect(HttpStatusCode.OK).Body;
        Assert.True(pass.Int("errors") >= 1);
        Assert.True(pass.Int("integrityFailures") >= 1);
        Assert.Equal("won", await db.ScalarAsync<string>("SELECT status FROM social.calls WHERE id = $1", good));
        Assert.Equal("open", await db.ScalarAsync<string>("SELECT status FROM social.calls WHERE id = $1", poisoned));
        Assert.NotNull(await db.ScalarAsync<object>("SELECT verification_failed_at FROM social.calls WHERE id = $1", tampered));

        // The tampered Call is skipped from now on; the poisoned one is retried (and logged) each pass, blocking nothing.
        var again = (await ResolveNow(api)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(0, again.Int("integrityFailures"));
    }

    // ---- M5: the integrity verifier -----------------------------------------------------------------------------------

    private async Task<VerifierPass> RunVerifier()
    {
        await using var scope = Api.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IntegrityVerificationService>().RunPassAsync(CancellationToken.None);
    }

    [SkippableFact]
    public async Task M5_the_verifier_hides_and_reports_a_rewritten_post_and_marks_good_records_verified()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var author = await db.NewUserAsync();
        var (_, goodPost) = await NewThread(author, "Honest take");
        var (_, badPost) = await NewThread(author, "Bafana will qualify");
        Assert.True((await Api.GetJson($"/api/v1/social/posts/{goodPost}")).Body.IsNull("verified"));   // not checked yet

        await OwnerExec($"""
            ALTER TABLE social.posts DISABLE TRIGGER trg_guard;
            UPDATE social.posts SET body = 'Bafana will never qualify' WHERE id = {badPost};
            ALTER TABLE social.posts ENABLE TRIGGER trg_guard;
            """);
        var pass = await RunVerifier();
        Assert.True(pass.Failures >= 1);

        var bad = (await Api.GetJson($"/api/v1/social/posts/{badPost}")).Body;
        Assert.False(bad.Bool("verified"));
        Assert.True(bad.Bool("isHidden"));
        Assert.True(bad.IsNull("body"));
        Assert.True((await Api.GetJson($"/api/v1/social/posts/{goodPost}")).Body.Bool("verified"));
        var action = await db.ScalarAsync<string>("""
            SELECT a.action || ':' || COALESCE(a.moderator_id::text, 'system') FROM social.integrity_failures f JOIN social.mod_actions a ON a.id = f.action_id
            WHERE f.record_type = 'post' AND f.record_id = $1
            """, badPost);
        Assert.Equal("integrity_hide:system", action);
        Assert.True((await Api.GetJson("/api/v1/social/health")).Body.GetProperty("integrity").Int("integrityFailures") >= 1);
        // A second pass picks up where the first stopped and records nothing twice.
        await RunVerifier();
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.integrity_failures WHERE record_type = 'post' AND record_id = $1", badPost));
    }

    [SkippableFact]
    public async Task M5_a_post_forged_with_the_database_password_is_caught_and_hidden()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var victim = await db.NewUserAsync();
        var (threadId, _) = await NewThread(await db.NewUserAsync());
        var chain = $"thread:{threadId}";
        long forged;
        await using (var conn = new NpgsqlConnection(db.Db.ApiConnectionString))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            async Task<object?> Scalar(string sql, params object?[] args)
            {
                await using var cmd = new NpgsqlCommand(sql, conn, tx);
                foreach (var a in args) cmd.Parameters.Add(new NpgsqlParameter { Value = a ?? DBNull.Value });
                return await cmd.ExecuteScalarAsync();
            }
            await Scalar("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", chain);
            var head = (byte[])(await Scalar("SELECT entry_hash FROM social.ledger WHERE chain = $1 ORDER BY seq DESC LIMIT 1", chain))!;
            forged = (long)(await Scalar("SELECT nextval('social.posts_id_seq')"))!;
            var hash = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var seq = (long)(await Scalar("""
                INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
                VALUES ($1, 'post', $2, $3, $4, $5, $6, 'k-forged', clock_timestamp()) RETURNING seq
                """, chain, forged, hash, head, System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), new byte[64]))!;
            await Scalar("""
                INSERT INTO social.posts (id, thread_id, author_id, kind, body, created_at, content_hash, signature, key_id, ledger_seq)
                VALUES ($1, $2, $3, 'take', 'I support the other team', clock_timestamp(), $4, $5, 'k-forged', $6)
                """, forged, threadId, victim.Id, hash, new byte[64], seq);
            await tx.CommitAsync();
        }
        Assert.Equal("I support the other team", (await Api.GetJson($"/api/v1/social/posts/{forged}")).Body.Str("body"));   // served until checked

        await RunVerifier();
        var post = (await Api.GetJson($"/api/v1/social/posts/{forged}")).Body;
        Assert.False(post.Bool("verified"));
        Assert.True(post.IsNull("body"));
        // The garbage entry fails the first check it meets (its entry hash, then its unknown key and signature).
        Assert.False(string.IsNullOrWhiteSpace(await db.ScalarAsync<string>("SELECT problem FROM social.integrity_failures WHERE record_type = 'post' AND record_id = $1", forged)));
    }

    // ---- L1: suspended accounts lose their live connection; joins are limited -----------------------------------------

    [SkippableFact]
    public async Task L1_a_suspended_account_loses_its_hub_connection()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var roomId = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", await db.VisitorAsync())).Body[0].Long("id");
        var fan = await db.NewUserAsync();
        await using var connection = await HubClient.ConnectAsync(Api, fan.Token);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
        await connection.InvokeAsync<JsonElement>("JoinRoom", roomId);

        await OwnerExec("UPDATE app.users SET suspended_at = now() WHERE id = $1", fan.Id);
        Assert.True(await Api.Services.GetRequiredService<HubSessionMonitor>().CheckOnceAsync(CancellationToken.None) >= 1);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [SkippableFact]
    public async Task L1_hub_joins_are_rate_limited()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var roomId = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", await db.VisitorAsync())).Body[0].Long("id");
        await using var connection = await HubClient.ConnectAsync(Api, (await db.NewUserAsync()).Token);
        for (var i = 0; i < 10; i++) await connection.InvokeAsync<JsonElement>("JoinRoom", roomId);
        var refused = await Assert.ThrowsAsync<HubException>(() => connection.InvokeAsync<JsonElement>("JoinRoom", roomId));
        Assert.Equal("rate_limited", HubClient.Code(refused));
    }

    // ---- L4: private rooms aren't verifiable by outsiders ---------------------------------------------------------------

    [SkippableFact]
    public async Task L4_private_room_chains_and_messages_are_verifiable_only_by_members()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var owner = await db.NewUserAsync();
        var roomId = (await Api.PostJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", new { name = "Secret" }, owner.Token)).Body.Long("id");
        var messageId = (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "yes" }, owner.Token)).Expect(HttpStatusCode.Created).Body.Long("id");
        var stranger = await db.NewUserAsync();

        Assert.Equal("not_a_member", (await Api.GetJson($"/api/v1/social/integrity/chains/room:{roomId}/verify", stranger.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("not_a_member", (await Api.GetJson($"/api/v1/social/integrity/chains/room:{roomId}/verify")).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("not_a_member", (await Api.GetJson($"/api/v1/social/integrity/records/room_message/{messageId}")).Expect(HttpStatusCode.Forbidden).Code);
        Assert.True((await Api.GetJson($"/api/v1/social/integrity/chains/room:{roomId}/verify", owner.Token)).Expect(HttpStatusCode.OK).Body.Bool("ok"));
        (await Api.GetJson($"/api/v1/social/integrity/records/room_message/{messageId}", (await db.NewUserAsync(isAdmin: true)).Token)).Expect(HttpStatusCode.OK);
    }

    // ---- L5: resolving a report is atomic -------------------------------------------------------------------------------

    [SkippableFact]
    public async Task L5_two_moderators_resolving_one_report_write_one_action()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var (_, postId) = await NewThread(await db.NewUserAsync());
        var reportId = (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = postId, reason = "spam" }, (await db.NewUserAsync()).Token))
            .Expect(HttpStatusCode.Created).Body.Long("id");
        var a = await db.NewUserAsync(isAdmin: true);
        var b = await db.NewUserAsync(isAdmin: true);
        var results = await Task.WhenAll(new[] { a, b }.Select(m => Task.Run(() =>
            Api.PostJson($"/api/v1/social/mod/reports/{reportId}/resolve", new { action = "dismiss", reason = "not spam" }, m.Token))));
        Assert.Single(results, r => r.Status == HttpStatusCode.OK);
        Assert.Single(results, r => r.Code == "report_resolved");
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.mod_actions WHERE action = 'dismiss_report' AND target_id = $1", reportId));
    }

    [SkippableFact]
    public async Task L5_closing_a_report_on_an_already_hidden_item_is_a_signed_action()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var moderator = await db.NewUserAsync(isAdmin: true);
        var (_, postId) = await NewThread(await db.NewUserAsync());
        (await Api.PostJson($"/api/v1/social/mod/post/{postId}/hide", new { reason = "abuse" }, moderator.Token)).Expect(HttpStatusCode.OK);
        var reportId = (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = postId, reason = "abuse" }, (await db.NewUserAsync()).Token))
            .Body.Long("id");
        Assert.Equal("actioned", (await Api.PostJson($"/api/v1/social/mod/reports/{reportId}/resolve", new { action = "hide", reason = "already handled" }, moderator.Token))
            .Expect(HttpStatusCode.OK).Body.Str("status"));
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.mod_actions WHERE action = 'action_report' AND target_type = 'report' AND target_id = $1", reportId));
    }

    // ---- L6: no Calls into a hidden match thread ------------------------------------------------------------------------

    [SkippableFact]
    public async Task L6_no_calls_into_a_hidden_match_thread()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var threadId = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/thread", await db.VisitorAsync())).Body.Long("id");
        (await Api.PostJson($"/api/v1/social/mod/thread/{threadId}/hide", new { reason = "closed" }, (await db.NewUserAsync(isAdmin: true)).Token)).Expect(HttpStatusCode.OK);
        Assert.Equal("thread_hidden", (await Api.PostJson("/api/v1/social/calls", new { fixtureId = fixture.Id, template = "btts", @params = new { pick = "yes" }, confidence = 60 },
            (await db.NewUserAsync()).Token)).Expect(HttpStatusCode.Conflict).Code);
    }

    // ---- L7: database backstops ------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task L7_the_database_refuses_a_revision_of_someone_elses_post()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var (_, postId) = await NewThread(await db.NewUserAsync());
        var intruder = await db.NewUserAsync();
        await using var conn = new NpgsqlConnection(db.Db.ApiConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO social.post_revisions (post_id, revision_no, author_id, body, created_at, content_hash, signature, key_id, ledger_seq)
            VALUES ($1, 1, $2, 'words put in their mouth', clock_timestamp(), $3, $4, 'k', (SELECT ledger_seq FROM social.posts WHERE id = $1))
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = postId });
        cmd.Parameters.Add(new NpgsqlParameter { Value = intruder.Id });
        cmd.Parameters.Add(new NpgsqlParameter { Value = new byte[32] });
        cmd.Parameters.Add(new NpgsqlParameter { Value = new byte[64] });
        Assert.Equal("23514", (await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync())).SqlState);
    }

    // ---- I5: anonymous reads don't write ---------------------------------------------------------------------------------

    [SkippableFact]
    public async Task I5_anonymous_reads_dont_open_threads_or_rooms()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        Assert.Equal("thread_not_found", (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/thread")).Expect(HttpStatusCode.NotFound).Code);
        Assert.Empty((await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms")).Expect(HttpStatusCode.OK).Body.EnumerateArray());
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM social.threads WHERE fixture_id = $1", fixture.Id));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM social.rooms WHERE fixture_id = $1", fixture.Id));

        (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/thread", await db.VisitorAsync())).Expect(HttpStatusCode.OK);
        (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/thread")).Expect(HttpStatusCode.OK);   // now anyone can read it
    }

    // ---- I6: an undecryptable reporter isn't "user 0" --------------------------------------------------------------------

    [SkippableFact]
    public async Task I6_a_reporter_that_wont_decrypt_is_shown_as_unknown()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var moderator = await db.NewUserAsync(isAdmin: true);
        var (_, postId) = await NewThread(await db.NewUserAsync());
        var reportId = (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = postId, reason = "spam", note = "see this" }, (await db.NewUserAsync()).Token))
            .Body.Long("id");
        await OwnerExec($"""
            ALTER TABLE social.reports DISABLE TRIGGER trg_guard;
            UPDATE social.reports SET reporter_enc = '\x0102' WHERE id = {reportId};
            ALTER TABLE social.reports ENABLE TRIGGER trg_guard;
            """);
        var item = (await Api.GetJson("/api/v1/social/mod/reports?reveal=true&pageSize=50", moderator.Token)).Expect(HttpStatusCode.OK).Body
            .GetProperty("items").EnumerateArray().Single(r => r.Long("id") == reportId);
        Assert.True(item.IsNull("reporter"));
        Assert.Equal("see this", item.Str("note"));
    }

    // ---- 003 not live yet ------------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task Before_migration_003_resolution_refuses_and_everything_else_works()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var (server, _) = await TestDatabase.ServerAsync();
        var old = await TestDatabase.CreateAsync(server!, "social_no003", skipMigration: "003");
        using var api = new SocialApiFactory(old.ApiConnectionString, db.Tokens, settings: PostgresFixture.DefaultSettings);
        var sub = Guid.NewGuid();
        await old.ExecAsync("INSERT INTO app.users (email, username, auth_user_id, is_admin) VALUES ($1, $2, $3, true)", $"{sub:N}@example.invalid", "a_" + sub.ToString("N")[..10], sub);
        var token = db.Tokens.Create(sub, null);

        var created = (await api.PostJson("/api/v1/social/threads", new { title = "Before 003", body = "Still works" }, token)).Expect(HttpStatusCode.Created).Body;
        var post = (await api.GetJson($"/api/v1/social/posts/{created.GetProperty("firstPost").Long("id")}")).Expect(HttpStatusCode.OK).Body;
        Assert.True(post.IsNull("verified"));
        (await api.GetJson("/api/v1/social/leaderboard")).Expect(HttpStatusCode.OK);
        Assert.Equal("schema_not_ready", (await api.PostJson("/api/v1/social/admin/resolve-now", null, token)).Expect(HttpStatusCode.ServiceUnavailable).Code);
        (await api.GetJson("/api/v1/social/health")).Expect(HttpStatusCode.OK);
    }
}
