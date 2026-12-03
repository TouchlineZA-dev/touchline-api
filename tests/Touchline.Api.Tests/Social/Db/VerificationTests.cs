using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Touchline.Api.Social.Services;
using Touchline.Social.Core.Integrity;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>Public verification of records, chains and checkpoints, including records tampered with as the owner.</summary>
[Collection(DbCollection.Name)]
public sealed class VerificationTests(PostgresFixture db)
{
    private SocialApiFactory Api => db.Api;

    [SkippableFact]
    public async Task Every_record_type_verifies()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var other = await db.NewUserAsync();
        var moderator = await db.NewUserAsync(isAdmin: true);
        var created = (await Api.PostJson("/api/v1/social/threads", new { title = "Verify me", body = "Original" }, user.Token)).Body;
        var threadId = created.GetProperty("thread").Long("id");
        var postId = created.GetProperty("firstPost").Long("id");
        var revisionId = (await Api.PatchJson($"/api/v1/social/posts/{postId}", new { body = "Edited" }, user.Token)).Expect(HttpStatusCode.OK).Body.Int("revisionCount") > 0
            ? await db.ScalarAsync<long>("SELECT id FROM social.post_revisions WHERE post_id = $1", postId) : 0;
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var callId = (await Api.PostJson("/api/v1/social/calls", new { fixtureId = fixture.Id, template = "btts", @params = new { pick = "yes" }, confidence = 70 }, user.Token)).Body.Long("id");
        var voteId = (await Api.PutJson($"/api/v1/social/calls/{callId}/vote", new { side = "agree" }, other.Token)).Expect(HttpStatusCode.OK).Body.Long("id") > 0
            ? await db.ScalarAsync<long>("SELECT id FROM social.call_votes WHERE call_id = $1", callId) : 0;
        var roomId = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", await db.VisitorAsync())).Body[0].Long("id");
        var messageId = (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "Verify this message" }, user.Token)).Body.Long("id");
        var actionId = (await Api.PostJson($"/api/v1/social/mod/post/{postId}/hide", new { reason = "test" }, moderator.Token)).Body.GetProperty("action").Long("id");

        foreach (var (type, id) in new[] { ("thread", threadId), ("post", postId), ("post_revision", revisionId), ("call", callId), ("call_vote", voteId),
                     ("room_message", messageId), ("mod_action", actionId) })
        {
            var v = (await Api.GetJson($"/api/v1/social/integrity/records/{type}/{id}")).Expect(HttpStatusCode.OK).Body;
            Assert.True(v.Bool("ok"), $"{type} {id}: {v}");
            Assert.Equal(v.Str("storedContentHash"), v.Str("recomputedContentHash"));
            Assert.Equal(64, Convert.FromBase64String(v.Str("signature")!).Length);
            var checks = v.GetProperty("checks");
            Assert.True(checks.Bool("contentMatchesRow") && checks.Bool("contentMatchesLedger") && checks.Bool("ledgerLinkMatches") && checks.Bool("entryIntact") && checks.Bool("signatureValid"));
        }
        // A hidden post still verifies (hiding is a flag, not an edit).
        Assert.True((await Api.GetJson($"/api/v1/social/integrity/records/post/{postId}")).Body.Bool("ok"));
        Assert.Equal("invalid_record_type", (await Api.GetJson("/api/v1/social/integrity/records/user/1")).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("record_not_found", (await Api.GetJson("/api/v1/social/integrity/records/post/999999999")).Expect(HttpStatusCode.NotFound).Code);
    }

    [SkippableFact]
    public async Task A_record_changed_by_the_owner_fails_verification()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var created = (await Api.PostJson("/api/v1/social/threads", new { title = "Tamper target", body = "I never said Pirates are better" }, user.Token)).Body;
        var threadId = created.GetProperty("thread").Long("id");
        var postId = created.GetProperty("firstPost").Long("id");

        await db.ExecAsync($"""
            ALTER TABLE social.posts DISABLE TRIGGER trg_guard;
            UPDATE social.posts SET body = 'I said Pirates are better' WHERE id = {postId};
            ALTER TABLE social.posts ENABLE TRIGGER trg_guard;
            """);
        var v = (await Api.GetJson($"/api/v1/social/integrity/records/post/{postId}")).Expect(HttpStatusCode.OK).Body;
        Assert.False(v.Bool("ok"));
        Assert.False(v.GetProperty("checks").Bool("contentMatchesRow"));
        Assert.False(v.GetProperty("checks").Bool("contentMatchesLedger"));
        Assert.True(v.GetProperty("checks").Bool("signatureValid"));
        Assert.Contains("changed after publishing", v.Str("problem"));

        // Rewriting the stored hash too doesn't help: it no longer matches the signed ledger entry.
        await db.ExecAsync($"""
            ALTER TABLE social.posts DISABLE TRIGGER trg_guard;
            UPDATE social.posts SET content_hash = '\x{new string('a', 64)}' WHERE id = {postId};
            ALTER TABLE social.posts ENABLE TRIGGER trg_guard;
            """);
        Assert.False((await Api.GetJson($"/api/v1/social/integrity/records/post/{postId}")).Body.Bool("ok"));

        // The ledger itself is intact, so the chain still verifies; now change the ledger entry.
        var chain = $"thread:{threadId}";
        Assert.True((await Api.GetJson($"/api/v1/social/integrity/chains/{chain}/verify")).Expect(HttpStatusCode.OK).Body.Bool("ok"));
        await db.ExecAsync($"""
            ALTER TABLE social.ledger DISABLE TRIGGER trg_no_update;
            UPDATE social.ledger SET content_hash = '\x{new string('b', 64)}' WHERE record_type = 'post' AND record_id = {postId};
            ALTER TABLE social.ledger ENABLE TRIGGER trg_no_update;
            """);
        var broken = (await Api.GetJson($"/api/v1/social/integrity/chains/{chain}/verify")).Body;
        Assert.False(broken.Bool("ok"));
        Assert.Equal(await db.ScalarAsync<long>("SELECT ledger_seq FROM social.posts WHERE id = $1", postId), broken.Long("failedAtSeq"));
    }

    [SkippableFact]
    public async Task Chains_verify_in_pages()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var users = new[] { await db.NewUserAsync(), await db.NewUserAsync() };
        var threadId = (await Api.PostJson("/api/v1/social/threads", new { title = "Long thread", body = "First" }, users[0].Token)).Body.GetProperty("thread").Long("id");
        for (var i = 0; i < 4; i++) await Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = $"post {i}" }, users[i % 2].Token);
        var chain = $"thread:{threadId}";

        var all = (await Api.GetJson($"/api/v1/social/integrity/chains/{chain}/verify")).Expect(HttpStatusCode.OK).Body;
        Assert.True(all.Bool("ok"));
        Assert.Equal(5, all.Int("entriesChecked"));
        Assert.True(all.IsNull("nextFromSeq"));

        var first = (await Api.GetJson($"/api/v1/social/integrity/chains/{chain}/verify?limit=2")).Body;
        Assert.Equal(2, first.Int("entriesChecked"));
        var next = first.Long("nextFromSeq");
        var second = (await Api.GetJson($"/api/v1/social/integrity/chains/{chain}/verify?fromSeq={next}&limit=5000")).Body;
        Assert.True(second.Bool("ok"));
        Assert.Equal(3, second.Int("entriesChecked"));
        Assert.Equal(all.Str("headHash"), second.Str("headHash"));

        Assert.Equal(5000, (await Api.GetJson($"/api/v1/social/integrity/chains/{chain}/verify?limit=999999")).Body.Int("limit"));
        Assert.Equal("invalid_chain", (await Api.GetJson("/api/v1/social/integrity/chains/DROP%20TABLE/verify")).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("chain_not_found", (await Api.GetJson("/api/v1/social/integrity/chains/thread:999999999/verify")).Expect(HttpStatusCode.NotFound).Code);
    }

    [SkippableFact]
    public async Task Checkpoints_sign_every_chain_head_and_the_root_recomputes()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var moderator = await db.NewUserAsync(isAdmin: true);
        await Api.PostJson("/api/v1/social/threads", new { title = "Before checkpoint", body = "x" }, (await db.NewUserAsync()).Token);
        Assert.Equal("not_moderator", (await Api.PostJson("/api/v1/social/admin/checkpoints", null, (await db.NewUserAsync()).Token)).Expect(HttpStatusCode.Forbidden).Code);

        var cp = (await Api.PostJson("/api/v1/social/admin/checkpoints", null, moderator.Token)).Expect(HttpStatusCode.Created).Body;
        Assert.True(cp.Bool("rootMatches"));
        Assert.True(cp.Bool("signatureValid"));

        // Recompute the root from the ledger's heads at that moment, as an outsider would from the published file.
        var heads = cp.GetProperty("heads").EnumerateArray()
            .Select(h => new ChainHead(h.Str("chain")!, h.Long("seq"), Convert.FromHexString(h.Str("entryHash")!))).ToList();
        Assert.Equal(cp.Int("chainCount"), heads.Count);
        foreach (var head in heads)
        {
            var stored = await db.ScalarAsync<byte[]>("SELECT entry_hash FROM social.ledger WHERE seq = $1", head.Seq);
            Assert.Equal(stored, head.EntryHash);
        }
        var root = Checkpoint.RootHash(heads, cp.Long("lastSeq"), cp.GetProperty("createdAt").GetDateTimeOffset());
        Assert.Equal(cp.Str("rootHash"), Hashing.ToHex(root));
        var keys = Api.Services.GetRequiredService<IntegrityKeys>();
        Assert.True(keys.Signing.Verify(cp.Str("keyId")!, root, Convert.FromBase64String(cp.Str("signature")!)));

        var latest = (await Api.GetJson("/api/v1/social/integrity/checkpoints/latest")).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(cp.Long("id"), latest.Long("id"));
        Assert.Contains((await Api.GetJson("/api/v1/social/integrity/checkpoints")).Expect(HttpStatusCode.OK).Body.GetProperty("items").EnumerateArray(),
            c => c.Long("id") == cp.Long("id"));
    }
}
