using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Touchline.Api.Social.Services;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>
/// The language and link policy end to end (REST and hub), on the placeholder terms and link rules PostgresFixture seeds.
/// Placeholder words only: the real term list never appears in the repo or in tests.
/// </summary>
[Collection(DbCollection.Name)]
public sealed class LanguagePolicyTests(PostgresFixture db)
{
    private SocialApiFactory Api => db.Api;

    private static readonly string[] Terms =
    [
        PostgresFixture.BlockedTerm, PostgresFixture.SwearTerm, PostgresFixture.SexualTerm, PostgresFixture.SoftenTerm, PostgresFixture.NguniTerm,
    ];

    private async Task<long> NewThread(TestUser user, string body = "Opening post") =>
        (await Api.PostJson("/api/v1/social/threads", new { title = "Language test", body }, user.Token)).Expect(HttpStatusCode.Created)
            .Body.GetProperty("thread").Long("id");

    private Task<Http.Result> Post(long threadId, TestUser user, string body) =>
        Api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body }, user.Token);

    /// <summary>The response never names the matched word, phrase, list or rule.</summary>
    private static void AssertNoTerm(JsonElement body)
    {
        var text = body.ToString();
        foreach (var term in Terms) Assert.DoesNotContain(term, text, StringComparison.OrdinalIgnoreCase);
        foreach (var word in new[] { "\"hate\"", "\"swear\"", "\"soften\"", PostgresFixture.BlockedDomain })
        {
            Assert.DoesNotContain(word, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static void AssertShape(JsonElement body, string code, string title, string message, bool strike, bool hasMutedUntil)
    {
        Assert.Equal(code, body.Str("code"));
        Assert.Equal(title, body.Str("title"));
        Assert.Equal(message, body.Str("message"));
        Assert.Equal(strike, body.Bool("strike"));
        Assert.Equal(hasMutedUntil, !body.IsNull("mutedUntil"));
        if (hasMutedUntil) Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$", body.Str("mutedUntil")!);
    }

    private const string BlockedMessage =
        "Touchline has zero tolerance for hate speech, slurs, threats or harassment. This wasn't posted, and your account is muted for 24 hours. Repeated breaks can lead to a permanent ban.";
    private const string KeepCleanMessage = "Touchline is a clean space for every fan. Your post has language we don't allow, so please edit it and try again.";
    private const string CooldownMessage = "You've tried to post blocked language a few times. You can post again in 15 minutes.";
    private const string LinkMessage = "Links are only allowed to trusted football and news sites.";

    // ---- soften ----------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task Soften_replaces_the_word_before_signing_so_the_ledger_holds_the_softened_text_and_it_verifies()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var created = (await Api.PostJson("/api/v1/social/threads", new { title = "Zzheck of a derby", body = "What a zzheck of a game. ZZHECK!" }, user.Token))
            .Expect(HttpStatusCode.Created).Body;
        var threadId = created.GetProperty("thread").Long("id");
        var postId = created.GetProperty("firstPost").Long("id");
        Assert.Equal("Zzgosh of a derby", created.GetProperty("thread").Str("title"));
        Assert.Equal("What a zzgosh of a game. Zzgosh!", await db.ScalarAsync<string>("SELECT body FROM social.posts WHERE id = $1", postId));

        var edit = (await Api.PatchJson($"/api/v1/social/posts/{postId}", new { body = "Edited: zzheck" }, user.Token)).Expect(HttpStatusCode.OK);
        Assert.Equal("Edited: zzgosh", await db.ScalarAsync<string>("SELECT body FROM social.post_revisions WHERE post_id = $1", postId));

        foreach (var (type, id) in new[] { ("thread", threadId), ("post", postId) })
        {
            var v = (await Api.GetJson($"/api/v1/social/integrity/records/{type}/{id}")).Expect(HttpStatusCode.OK).Body;
            Assert.True(v.Bool("ok"), v.ToString());
        }
        Assert.True((await Api.GetJson($"/api/v1/social/integrity/chains/thread:{threadId}/verify")).Expect(HttpStatusCode.OK).Body.Bool("ok"));
        Assert.DoesNotContain(PostgresFixture.SoftenTerm, edit.Body.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    // ---- hate ------------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task Hate_is_refused_with_a_strike_a_signed_24_hour_mute_and_nothing_stored()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var other = await db.NewUserAsync();
        var threadId = await NewThread(other);
        var otherPost = (await Post(threadId, other, "A fine post")).Expect(HttpStatusCode.Created).Body.Long("id");
        var ledgerBefore = await db.ScalarAsync<long>("SELECT count(*) FROM social.ledger WHERE chain = $1", $"thread:{threadId}");

        var before = DateTimeOffset.UtcNow;
        var refused = (await Post(threadId, user, "you zz5lurt3st")).Expect(HttpStatusCode.BadRequest);
        AssertShape(refused.Body, "blocked_content", "Post not published", BlockedMessage, strike: true, hasMutedUntil: true);
        var until = DateTimeOffset.Parse(refused.Body.Str("mutedUntil")!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(until, before.AddHours(24).AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(24).AddMinutes(1));
        AssertNoTerm(refused.Body);

        // Nothing reached the content tables or the thread's chain.
        Assert.Equal(ledgerBefore, await db.ScalarAsync<long>("SELECT count(*) FROM social.ledger WHERE chain = $1", $"thread:{threadId}"));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM social.posts WHERE author_id = $1", user.Id));

        // The strike is a signed system mod action on the user, and a language event with the term id (no text).
        var actionId = await db.ScalarAsync<long>("SELECT id FROM social.mod_actions WHERE action = 'auto_mute' AND target_type = 'user' AND target_id = $1", (long)user.Id);
        Assert.True(await db.ScalarAsync<bool>("SELECT moderator_id IS NULL FROM social.mod_actions WHERE id = $1", actionId));
        Assert.True((await Api.GetJson($"/api/v1/social/integrity/records/mod_action/{actionId}")).Expect(HttpStatusCode.OK).Body.Bool("ok"));
        Assert.Equal(1L, await db.ScalarAsync<long>("""
            SELECT count(*) FROM social.language_events e JOIN social.language_terms t ON t.id = e.term_id
            WHERE e.user_id = $1 AND e.kind = 'hate' AND t.list = 'hate'
            """, user.Id));

        // Muted: every write except reports is 403 muted with the same mutedUntil; reads still work.
        var expected = $"You broke Touchline's community rules, so you can't post or chat until {ModerationMessages.FanTime(until)}. You can still read and follow matches.";
        foreach (var write in new[]
                 {
                     Post(threadId, user, "a perfectly clean post"),
                     Api.PostJson("/api/v1/social/threads", new { title = "Clean", body = "Clean" }, user.Token),
                     Api.PutJson($"/api/v1/social/posts/{otherPost}/vote", new { up = true }, user.Token),
                 })
        {
            var muted = (await write).Expect(HttpStatusCode.Forbidden);
            AssertShape(muted.Body, "muted", "You're muted", expected, strike: false, hasMutedUntil: true);
            Assert.Equal(refused.Body.Str("mutedUntil"), muted.Body.Str("mutedUntil"));
        }
        (await Api.GetJson($"/api/v1/social/threads/{threadId}/posts", user.Token)).Expect(HttpStatusCode.OK);

        // A muted fan can still report (team decision): the mute check doesn't apply to reports. The note still goes
        // through the language policy, and the reports rate limit still applies (RateLimitTests).
        var report = (await Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = otherPost, reason = "spam" }, user.Token))
            .Expect(HttpStatusCode.Created);
        Assert.Equal("open", report.Body.Str("status"));
        var swearNote = (await Api.PostJson("/api/v1/social/reports", new { targetType = "thread", targetId = threadId, reason = "other", note = PostgresFixture.SwearTerm }, user.Token))
            .Expect(HttpStatusCode.BadRequest);
        Assert.Equal("keep_it_clean", swearNote.Code);
    }

    [SkippableFact]
    public async Task A_muted_fans_reports_are_accepted_but_still_rate_limited()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var api = db.CreateApi(settings: new Dictionary<string, string?> { ["Social:RateLimits:ReportsPerHour"] = "2" });   // disposed by the fixture
        var author = await db.NewUserAsync();
        var user = await db.NewUserAsync();
        var threadId = (await api.PostJson("/api/v1/social/threads", new { title = "Report limit", body = "Opening post" }, author.Token))
            .Expect(HttpStatusCode.Created).Body.GetProperty("thread").Long("id");
        var posts = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            posts.Add((await api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = $"post {i}" }, author.Token))
                .Expect(HttpStatusCode.Created).Body.Long("id"));
        }
        (await api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = PostgresFixture.BlockedTerm }, user.Token)).Expect(HttpStatusCode.BadRequest);
        (await api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = "clean" }, user.Token)).Expect(HttpStatusCode.Forbidden);   // muted

        (await api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = posts[0], reason = "spam" }, user.Token)).Expect(HttpStatusCode.Created);
        (await api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = posts[1], reason = "spam" }, user.Token)).Expect(HttpStatusCode.Created);
        var limited = (await api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = posts[2], reason = "spam" }, user.Token))
            .Expect(HttpStatusCode.TooManyRequests);
        Assert.Equal("rate_limited", limited.Code);
    }

    [SkippableTheory]
    [InlineData("amazzstem")]
    [InlineData("umuzzstem")]
    [InlineData("ISIZZSTEM")]
    public async Task Nguni_terms_are_caught_after_other_noun_prefixes(string word)
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var threadId = await NewThread(await db.NewUserAsync());
        var refused = (await Post(threadId, user, $"so {word} today")).Expect(HttpStatusCode.BadRequest);
        Assert.Equal("blocked_content", refused.Code);
        Assert.DoesNotContain(word, refused.Body.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task Hate_beats_swearing_even_when_the_swear_word_comes_first_in_another_field()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var refused = (await Api.PostJson("/api/v1/social/threads", new { title = "zzsweartest", body = "zzslurtest" }, user.Token)).Expect(HttpStatusCode.BadRequest);
        Assert.Equal("blocked_content", refused.Code);
    }

    // ---- swear and cooldown ------------------------------------------------------------------------------

    [SkippableFact]
    public async Task Swearing_is_refused_without_a_strike_and_five_in_an_hour_start_a_15_minute_cooldown()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var threadId = await NewThread(await db.NewUserAsync());
        for (var i = 1; i <= 4; i++)
        {
            var refused = (await Post(threadId, user, $"zzswe4rtest number {i}")).Expect(HttpStatusCode.BadRequest);
            AssertShape(refused.Body, "keep_it_clean", "Keep it clean", KeepCleanMessage, strike: false, hasMutedUntil: false);
            AssertNoTerm(refused.Body);
        }
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM social.mod_actions WHERE action = 'auto_mute' AND target_id = $1", (long)user.Id));

        var before = DateTimeOffset.UtcNow;
        var fifth = (await Post(threadId, user, "zzsweartest again")).Expect(HttpStatusCode.BadRequest);
        AssertShape(fifth.Body, "keep_it_clean_cooldown", "Take a breather", CooldownMessage, strike: false, hasMutedUntil: true);
        var until = DateTimeOffset.Parse(fifth.Body.Str("mutedUntil")!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(until, before.AddMinutes(15).AddSeconds(-5), DateTimeOffset.UtcNow.AddMinutes(15).AddSeconds(5));

        // During the cooldown even clean text waits.
        Assert.Equal("keep_it_clean_cooldown", (await Post(threadId, user, "a clean post")).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal(5L, await db.ScalarAsync<long>("SELECT count(*) FROM social.language_events WHERE user_id = $1 AND kind = 'swear'", user.Id));
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.language_events WHERE user_id = $1 AND kind = 'cooldown'", user.Id));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM social.posts WHERE author_id = $1", user.Id));
    }

    [SkippableFact]
    public async Task Every_text_field_goes_through_the_policy()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var owner = await db.NewUserAsync();
        var threadId = await NewThread(owner);
        var postId = (await Post(threadId, owner, "Clean")).Expect(HttpStatusCode.Created).Body.Long("id");
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var roomId = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", await db.VisitorAsync())).Body[0].Long("id");
        var moderator = await db.NewUserAsync(isAdmin: true);

        async Task<Http.Result> As(Func<TestUser, Task<Http.Result>> write) => await write(await db.NewUserAsync());
        var writes = new (string Field, Func<Task<Http.Result>> Write)[]
        {
            ("thread title", () => As(u => Api.PostJson("/api/v1/social/threads", new { title = "zzsweartest", body = "fine" }, u.Token))),
            ("thread body", () => As(u => Api.PostJson("/api/v1/social/threads", new { title = "fine", body = "zzsweartest" }, u.Token))),
            ("post body", () => As(u => Post(threadId, u, "zzsweartest"))),
            ("post edit", () => Api.PatchJson($"/api/v1/social/posts/{postId}", new { body = "zzsweartest" }, owner.Token)),
            ("call reasoning", () => As(u => Api.PostJson("/api/v1/social/calls",
                new { fixtureId = fixture.Id, template = "btts", @params = new { pick = "yes" }, confidence = 70, reasoning = "zzsweartest" }, u.Token))),
            ("room name", () => As(u => Api.PostJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", new { name = "zzsweartest" }, u.Token))),
            ("room message", () => As(u => Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "zzsweartest" }, u.Token))),
            ("report note", () => As(u => Api.PostJson("/api/v1/social/reports", new { targetType = "post", targetId = postId, reason = "other", note = "zzsweartest" }, u.Token))),
            ("moderator reason", () => Api.PostJson($"/api/v1/social/mod/post/{postId}/hide", new { reason = "zzsweartest" }, moderator.Token)),
        };
        foreach (var (field, write) in writes)
        {
            var result = await write();
            Assert.True(result.Status == HttpStatusCode.BadRequest && result.Code == "keep_it_clean", $"{field}: {(int)result.Status} {result.Body}");
            AssertNoTerm(result.Body);
        }
    }

    // ---- links -------------------------------------------------------------------------------------------

    [SkippableTheory]
    [InlineData("read https://example.co.za/report", true)]
    [InlineData("read live.example.co.za/a?b=1", true)]                  // subdomain of an allowed domain
    [InlineData("read www.footballsite.com", true)]
    [InlineData("read example.co.za/zzsweartest", true)]                 // a swear word inside an allowed link is left to the link rules
    [InlineData("go to unknownsite.com now", false)]                    // bare unknown domain
    [InlineData("https://bit.ly/abc", false)]                           // shortener
    [InlineData("http://192.168.0.5/stream", false)]                    // IP host
    [InlineData("see bad.footballsite.com/x", false)]                   // block rule beats the parent allow
    public async Task Links_to_trusted_sites_pass_and_everything_else_is_refused_without_a_strike(string body, bool allowed)
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var threadId = await NewThread(await db.NewUserAsync());
        var result = await Post(threadId, user, body);
        if (allowed)
        {
            result.Expect(HttpStatusCode.Created);
            return;
        }
        result.Expect(HttpStatusCode.BadRequest);
        AssertShape(result.Body, "link_not_allowed", "Link not allowed", LinkMessage, strike: false, hasMutedUntil: false);
        AssertNoTerm(result.Body);
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.language_events WHERE user_id = $1 AND kind = 'link_block'", user.Id));
        // No strike: the next clean post works.
        (await Post(threadId, user, "clean")).Expect(HttpStatusCode.Created);
    }

    [SkippableTheory]
    [InlineData("see https://anything.xxx")]                           // adult top-level domain
    [InlineData("see www.site.adult/page")]
    [InlineData("see https://example.co.za/zzsexytest")]              // a term in a sex category inside an otherwise allowed link
    [InlineData("see https://www.zzadultsite.com/x")]                 // a block rule in the adult category (subdomain too)
    public async Task Adult_links_earn_a_strike(string body)
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var threadId = await NewThread(await db.NewUserAsync());
        var result = (await Post(threadId, user, body)).Expect(HttpStatusCode.BadRequest);
        AssertShape(result.Body, "blocked_content", "Post not published", BlockedMessage, strike: true, hasMutedUntil: true);
        AssertNoTerm(result.Body);
        Assert.Equal("muted", (await Post(threadId, user, "clean")).Expect(HttpStatusCode.Forbidden).Code);
    }

    // ---- hub ---------------------------------------------------------------------------------------------

    private static JsonElement HubBody(HubException e) =>
        JsonDocument.Parse(Regex.Match(e.Message, @"HubException: (\{.*\})$", RegexOptions.Singleline).Groups[1].Value).RootElement.Clone();

    [SkippableFact]
    public async Task The_hub_refuses_the_same_way_as_rest_with_the_same_body()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var roomId = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", await db.VisitorAsync())).Body[0].Long("id");
        var user = await db.NewUserAsync();
        await using var hub = await HubClient.ConnectAsync(Api, user.Token);
        await hub.InvokeAsync<JsonElement>("JoinRoom", roomId);

        var swear = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<JsonElement>("SendMessage", roomId, "zzsweartest"));
        AssertShape(HubBody(swear), "keep_it_clean", "Keep it clean", KeepCleanMessage, strike: false, hasMutedUntil: false);
        Assert.DoesNotContain(PostgresFixture.SwearTerm, swear.Message, StringComparison.OrdinalIgnoreCase);

        var link = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<JsonElement>("SendMessage", roomId, "unknownsite.com"));
        Assert.Equal("link_not_allowed", HubBody(link).Str("code"));

        var softened = await hub.InvokeAsync<JsonElement>("SendMessage", roomId, "Zzheck yes");
        Assert.Equal("Zzgosh yes", softened.Str("body"));

        var hate = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<JsonElement>("SendMessage", roomId, "zzslurtest"));
        AssertShape(HubBody(hate), "blocked_content", "Post not published", BlockedMessage, strike: true, hasMutedUntil: true);
        Assert.DoesNotContain(PostgresFixture.BlockedTerm, hate.Message, StringComparison.OrdinalIgnoreCase);

        var muted = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync<JsonElement>("SendMessage", roomId, "clean now"));
        Assert.Equal("muted", HubBody(muted).Str("code"));
        var react = await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync("React", roomId, "goal"));
        Assert.Equal("muted", HubBody(react).Str("code"));
    }

    // ---- term store ----------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task With_no_terms_or_rules_nothing_is_blocked_and_before_migration_004_nothing_crashes()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var (server, _) = await TestDatabase.ServerAsync();
        foreach (var skip in new string?[] { null, "004" })
        {
            var empty = await TestDatabase.CreateAsync(server!, skip is null ? "lang_empty" : "lang_pre004", skip);
            using var api = new SocialApiFactory(empty.ApiConnectionString, db.Tokens, null, PostgresFixture.DefaultSettings);
            var sub = Guid.NewGuid();
            var id = await empty.ScalarAsync<int>("INSERT INTO app.users (email, username, auth_user_id) VALUES ($1, $2, $3) RETURNING id",
                $"{sub:N}@example.invalid", "fan_" + sub.ToString("N")[..12], sub);
            var token = db.Tokens.Create(sub, $"{sub:N}@example.invalid");
            var body = $"zzsweartest zzslurtest zzheck unknownsite.com user {id}";
            var created = (await api.PostJson("/api/v1/social/threads", new { title = "No policy", body }, token)).Expect(HttpStatusCode.Created).Body;
            Assert.Equal(body, created.GetProperty("firstPost").Str("body"));
        }
    }

    [SkippableFact]
    public async Task A_failed_reload_keeps_the_last_good_copy()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var (server, _) = await TestDatabase.ServerAsync();
        var isolated = await TestDatabase.CreateAsync(server!, "lang_reload");
        await isolated.ExecAsync($"INSERT INTO social.language_terms (term, list) VALUES ('{PostgresFixture.SwearTerm}', 'swear')");
        using var api = new SocialApiFactory(isolated.ApiConnectionString, db.Tokens, null, PostgresFixture.DefaultSettings);
        var store = api.Services.GetRequiredService<TermStore>();
        Assert.Equal(1, (await store.RefreshAsync()).TermCount);

        // Break the reload (the query fails; the table is still there, so it isn't mistaken for "migration not live").
        await isolated.ExecAsync("ALTER TABLE social.language_terms RENAME COLUMN category TO category_broken");
        try
        {
            var kept = await store.RefreshAsync();
            Assert.Equal(1, kept.TermCount);
            Assert.Equal("keep_it_clean", (await api.PostJson("/api/v1/social/threads", new { title = "t", body = PostgresFixture.SwearTerm },
                await IsolatedUserAsync(isolated))).Expect(HttpStatusCode.BadRequest).Code);
        }
        finally
        {
            await isolated.ExecAsync("ALTER TABLE social.language_terms RENAME COLUMN category_broken TO category");
        }
    }

    private async Task<string> IsolatedUserAsync(TestDb isolated)
    {
        var sub = Guid.NewGuid();
        await isolated.ExecAsync("INSERT INTO app.users (email, username, auth_user_id) VALUES ($1, $2, $3)",
            $"{sub:N}@example.invalid", "fan_" + sub.ToString("N")[..12], sub);
        return db.Tokens.Create(sub, $"{sub:N}@example.invalid");
    }
}
