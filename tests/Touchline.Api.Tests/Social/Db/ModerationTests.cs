using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Touchline.Api.Social.Services;
using Touchline.Social.Core.Integrity;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>Hiding, the moderation log and reports (encrypted at rest), against a real database.</summary>
[Collection(DbCollection.Name)]
public sealed class ModerationTests(PostgresFixture db)
{
    private SocialApiFactory Api => db.Api;

    private async Task<(long ThreadId, long PostId)> NewThread(TestUser user)
    {
        var r = (await Api.PostJson("/api/v1/social/threads", new { title = "Mod test", body = "Some take" }, user.Token)).Expect(HttpStatusCode.Created).Body;
        return (r.GetProperty("thread").Long("id"), r.GetProperty("firstPost").Long("id"));
    }

    private async Task<(long RoomId, long MessageId)> NewMessage(TestUser user, string body = "nasty message")
    {
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var roomId = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", await db.VisitorAsync())).Body[0].Long("id");
        var messageId = (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body }, user.Token)).Expect(HttpStatusCode.Created).Body.Long("id");
        return (roomId, messageId);
    }

    [SkippableFact]
    public async Task Moderators_hide_and_unhide_with_signed_chained_actions()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var author = await db.NewUserAsync();
        var moderator = await db.NewUserAsync(isAdmin: true);
        var (threadId, postId) = await NewThread(author);

        var hidden = (await Api.PostJson($"/api/v1/social/mod/post/{postId}/hide", new { reason = "Abusive" }, moderator.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.True(hidden.Bool("isHidden"));
        Assert.Equal("hide", hidden.GetProperty("action").Str("action"));
        Assert.Equal(moderator.Id, await db.ScalarAsync<int>("SELECT hidden_by FROM social.posts WHERE id = $1", postId));
        Assert.True((await Api.GetJson($"/api/v1/social/posts/{postId}")).Body.Bool("isHidden"));
        // Nobody edits other people's words: the text is still there, only flagged.
        Assert.Equal("Some take", await db.ScalarAsync<string>("SELECT body FROM social.posts WHERE id = $1", postId));
        Assert.Equal("no_change", (await Api.PostJson($"/api/v1/social/mod/post/{postId}/hide", new { reason = "Again" }, moderator.Token)).Expect(HttpStatusCode.Conflict).Code);

        (await Api.PostJson($"/api/v1/social/mod/post/{postId}/unhide", new { reason = "Appeal upheld" }, moderator.Token)).Expect(HttpStatusCode.OK);
        Assert.False((await Api.GetJson($"/api/v1/social/posts/{postId}")).Body.Bool("isHidden"));
        Assert.Null(await db.ScalarAsync<object>("SELECT hidden_reason FROM social.posts WHERE id = $1", postId) as string);

        (await Api.PostJson($"/api/v1/social/mod/thread/{threadId}/hide", new { reason = "Spam thread" }, moderator.Token)).Expect(HttpStatusCode.OK);
        Assert.True((await Api.GetJson($"/api/v1/social/threads/{threadId}")).Body.Bool("isHidden"));

        var log = (await Api.GetJson("/api/v1/social/mod/actions?pageSize=50", moderator.Token)).Expect(HttpStatusCode.OK).Body.GetProperty("items");
        Assert.Contains(log.EnumerateArray(), a => a.Str("action") == "unhide" && a.Long("targetId") == postId && a.Str("reason") == "Appeal upheld");

        var keys = Api.Services.GetRequiredService<IntegrityKeys>();
        var chain = await Api.Services.GetRequiredService<LedgerReader>().ChainAsync(Chains.Moderation);
        Assert.True(chain.Count >= 3);
        var check = ChainVerifier.Verify(Chains.Moderation, chain, keys.Signing);
        Assert.True(check.Ok, check.Problem);
        Assert.All(chain, e => Assert.Equal("mod_action", e.RecordType));
    }

    [SkippableFact]
    public async Task Normal_users_cant_moderate()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var author = await db.NewUserAsync();
        var (_, postId) = await NewThread(author);
        Assert.Equal("not_moderator", (await Api.PostJson($"/api/v1/social/mod/post/{postId}/hide", new { reason = "mine" }, author.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("not_moderator", (await Api.GetJson("/api/v1/social/mod/actions", author.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("not_moderator", (await Api.GetJson("/api/v1/social/mod/reports", author.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("token_missing", (await Api.PostJson($"/api/v1/social/mod/post/{postId}/hide", new { reason = "x" })).Expect(HttpStatusCode.Unauthorized).Code);
        Assert.False(await db.ScalarAsync<bool>("SELECT is_hidden FROM social.posts WHERE id = $1", postId));

        var moderator = await db.NewUserAsync(isAdmin: true);
        Assert.Equal("invalid_target", (await Api.PostJson($"/api/v1/social/mod/call/{postId}/hide", new { reason = "x" }, moderator.Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("target_not_found", (await Api.PostJson("/api/v1/social/mod/post/999999999/hide", new { reason = "x" }, moderator.Token)).Expect(HttpStatusCode.NotFound).Code);
        Assert.Equal("invalid_text", (await Api.PostJson($"/api/v1/social/mod/post/{postId}/hide", new { reason = " " }, moderator.Token)).Expect(HttpStatusCode.BadRequest).Code);
    }

    [SkippableFact]
    public async Task Hidden_room_messages_are_removed_live()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var recorder = new RecordingBroadcaster();
        var api = db.CreateApi(services: s => s.Replace(ServiceDescriptor.Singleton<LiveBroadcaster>(recorder)));
        var (roomId, messageId) = await NewMessage(await db.NewUserAsync());
        var moderator = await db.NewUserAsync(isAdmin: true);

        (await api.PostJson($"/api/v1/social/mod/room_message/{messageId}/hide", new { reason = "Abuse" }, moderator.Token)).Expect(HttpStatusCode.OK);
        var hidden = Assert.Single(recorder.Events.OfType<MessageHiddenEvent>());
        Assert.Equal((roomId, messageId), (hidden.RoomId, hidden.MessageId));
        Assert.True((await Api.GetJson($"/api/v1/social/rooms/{roomId}/messages")).Body.EnumerateArray().Single(m => m.Long("id") == messageId).Bool("isHidden"));

        (await api.PostJson($"/api/v1/social/mod/room/{roomId}/hide", new { reason = "Closed" }, moderator.Token)).Expect(HttpStatusCode.OK);
        Assert.Equal("room_hidden", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "hello?" }, (await db.NewUserAsync()).Token))
            .Expect(HttpStatusCode.Conflict).Code);
    }

    [SkippableFact]
    public async Task Reports_are_encrypted_at_rest_and_once_per_person()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var author = await db.NewUserAsync();
        var reporter = await db.NewUserAsync();
        var (_, postId) = await NewThread(author);

        var receipt = (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = postId, reason = "abuse", note = "He called me names, see post", reporterId = 1 }, reporter.Token))
            .Expect(HttpStatusCode.Created).Body;
        Assert.Equal("open", receipt.Str("status"));
        Assert.False(receipt.TryGetProperty("reporter", out _));

        // The raw row holds neither the user id nor the note in the clear.
        var raw = await db.ScalarAsync<byte[]>("SELECT reporter_enc FROM social.reports WHERE id = $1", receipt.Long("id"));
        var note = await db.ScalarAsync<byte[]>("SELECT note_enc FROM social.reports WHERE id = $1", receipt.Long("id"));
        Assert.DoesNotContain(reporter.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), Encoding.UTF8.GetString(raw));
        Assert.DoesNotContain("names", Encoding.UTF8.GetString(note));
        var keys = Api.Services.GetRequiredService<IntegrityKeys>();
        Assert.Equal(reporter.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), keys.Encryption.Decrypt(raw, ModerationService.ReporterContext));
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() => keys.Encryption.Decrypt(raw, ModerationService.NoteContext));
        var lookup = await db.ScalarAsync<byte[]>("SELECT reporter_lookup FROM social.reports WHERE id = $1", receipt.Long("id"));
        Assert.Equal(keys.Encryption.Lookup("report", $"post:{postId}:{reporter.Id}"), lookup);

        Assert.Equal("already_reported", (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = postId, reason = "spam" }, reporter.Token))
            .Expect(HttpStatusCode.Conflict).Code);
        (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = postId, reason = "spam" }, (await db.NewUserAsync()).Token)).Expect(HttpStatusCode.Created);

        Assert.Equal("invalid_request", (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = postId, reason = "boring" }, reporter.Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("target_not_found", (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = 999999999, reason = "spam" }, reporter.Token)).Expect(HttpStatusCode.NotFound).Code);
        Assert.Equal("invalid_target", (await Api.PostJson("/api/v1/social/reports", new { targetType = "user", targetId = 1, reason = "spam" }, reporter.Token)).Expect(HttpStatusCode.BadRequest).Code);
    }

    [SkippableFact]
    public async Task The_queue_hides_reporters_unless_revealed_and_reveals_are_logged()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var author = await db.NewUserAsync();
        var reporter = await db.NewUserAsync();
        var moderator = await db.NewUserAsync(isAdmin: true);
        var (_, postId) = await NewThread(author);
        var reportId = (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = postId, reason = "hate", note = "Look at this" }, reporter.Token)).Body.Long("id");
        await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = postId, reason = "abuse" }, (await db.NewUserAsync()).Token);

        var queue = (await Api.GetJson("/api/v1/social/mod/reports?status=open&pageSize=50", moderator.Token)).Expect(HttpStatusCode.OK).Body.GetProperty("items");
        var mine = queue.EnumerateArray().Single(r => r.Long("id") == reportId);
        Assert.Equal("Look at this", mine.Str("note"));
        Assert.True(mine.IsNull("reporter"));
        Assert.Equal(2, mine.Int("reportsOnTarget"));
        var revealsBefore = await db.ScalarAsync<long>("SELECT count(*) FROM social.mod_actions WHERE action = 'reveal_reporter' AND target_id = $1", reportId);
        Assert.Equal(0L, revealsBefore);

        var revealed = (await Api.GetJson("/api/v1/social/mod/reports?status=open&reveal=true&pageSize=50", moderator.Token)).Expect(HttpStatusCode.OK).Body.GetProperty("items");
        var shown = revealed.EnumerateArray().Single(r => r.Long("id") == reportId);
        Assert.Equal(reporter.Id, shown.GetProperty("reporter").Int("userId"));
        Assert.Equal(1L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM social.mod_actions WHERE action = 'reveal_reporter' AND target_type = 'report' AND target_id = $1 AND moderator_id = $2", reportId, moderator.Id));
    }

    [SkippableFact]
    public async Task Resolving_reports_hides_or_dismisses()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var author = await db.NewUserAsync();
        var moderator = await db.NewUserAsync(isAdmin: true);
        var (_, badPost) = await NewThread(author);
        var (_, finePost) = await NewThread(await db.NewUserAsync());
        var first = (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = badPost, reason = "abuse" }, (await db.NewUserAsync()).Token)).Body.Long("id");
        var second = (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = badPost, reason = "hate" }, (await db.NewUserAsync()).Token)).Body.Long("id");
        var unfounded = (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = finePost, reason = "spam" }, (await db.NewUserAsync()).Token)).Body.Long("id");

        var hide = (await Api.PostJson($"/api/v1/social/mod/reports/{first}/resolve", new { action = "hide", reason = "Abusive language" }, moderator.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal("actioned", hide.Str("status"));
        Assert.True(await db.ScalarAsync<bool>("SELECT is_hidden FROM social.posts WHERE id = $1", badPost));
        Assert.Equal("actioned", await db.ScalarAsync<string>("SELECT status FROM social.reports WHERE id = $1", second));

        var dismiss = (await Api.PostJson($"/api/v1/social/mod/reports/{unfounded}/resolve", new { action = "dismiss", reason = "Not spam" }, moderator.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal("dismissed", dismiss.Str("status"));
        Assert.False(await db.ScalarAsync<bool>("SELECT is_hidden FROM social.posts WHERE id = $1", finePost));
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.mod_actions WHERE action = 'dismiss_report' AND target_id = $1", unfounded));

        Assert.Equal("report_resolved", (await Api.PostJson($"/api/v1/social/mod/reports/{unfounded}/resolve", new { action = "hide", reason = "x" }, moderator.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("report_not_found", (await Api.PostJson("/api/v1/social/mod/reports/999999999/resolve", new { action = "hide", reason = "x" }, moderator.Token)).Expect(HttpStatusCode.NotFound).Code);
    }

    [SkippableFact]
    public async Task Reveal_is_refused_until_migration_002_is_live()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var (server, _) = await TestDatabase.ServerAsync();
        var old = await TestDatabase.CreateAsync(server!, "social_no002", skipMigration: "002");
        using var api = new SocialApiFactory(old.ApiConnectionString, db.Tokens, settings: PostgresFixture.DefaultSettings);
        var author = await NewUser(old);
        var reporter = await NewUser(old);
        var moderator = await NewUser(old, admin: true);
        var postId = (await api.PostJson("/api/v1/social/threads", new { title = "t", body = "b" }, author.Token)).Expect(HttpStatusCode.Created).Body.GetProperty("firstPost").Long("id");
        (await api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = postId, reason = "spam" }, reporter.Token)).Expect(HttpStatusCode.Created);

        // Everything else works; reveal says the schema isn't ready and shows nobody.
        (await api.GetJson("/api/v1/social/mod/reports", moderator.Token)).Expect(HttpStatusCode.OK);
        var refused = (await api.GetJson("/api/v1/social/mod/reports?reveal=true", moderator.Token)).Expect(HttpStatusCode.ServiceUnavailable);
        Assert.Equal("schema_not_ready", refused.Code);
        Assert.DoesNotContain(reporter.Username, refused.Body.ToString());
    }

    private async Task<TestUser> NewUser(TestDb target, bool admin = false)
    {
        var sub = Guid.NewGuid();
        var name = "fan_" + sub.ToString("N")[..12];
        await target.ExecAsync("INSERT INTO app.users (email, username, auth_user_id, is_admin) VALUES ($1, $2, $3, $4)", $"{name}@example.invalid", name, sub, admin);
        var id = await target.ScalarAsync<int>("SELECT id FROM app.users WHERE auth_user_id = $1", sub);
        return new TestUser(id, sub, name, db.Tokens.Create(sub, null));
    }
}
