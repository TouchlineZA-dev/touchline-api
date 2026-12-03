using System.Net;
using Npgsql;
using Touchline.Api.Social.Services;
using Touchline.Social.Core.Integrity;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>Calls and votes end to end, including the database's own refusals.</summary>
[Collection(DbCollection.Name)]
public sealed class CallsTests(PostgresFixture db)
{
    private SocialApiFactory Api => db.Api;

    private Task<Http.Result> MakeCall(TestUser user, int fixtureId, string template = "match_result", object? parameters = null, int confidence = 80, string? reasoning = null) =>
        Api.PostJson("/api/v1/social/calls", new { fixtureId, template, @params = parameters ?? new { pick = "home" }, confidence, reasoning }, user.Token);

    [SkippableFact]
    public async Task Templates_are_listed()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var templates = (await Api.GetJson("/api/v1/social/calls/templates")).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(4, templates.GetArrayLength());
        Assert.Equal("total_goals", templates[2].Str("id"));
        Assert.Equal("line", templates[2].GetProperty("parameters")[0].Str("name"));
    }

    [SkippableFact]
    public async Task A_call_is_a_signed_post_in_the_match_thread()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1), home: "Chiefs", away: "Pirates");
        var user = await db.NewUserAsync();
        var call = (await MakeCall(user, fixture.Id)).Expect(HttpStatusCode.Created).Body;
        Assert.Equal("Chiefs to win", call.Str("description"));
        Assert.True(call.IsNull("reasoning"));
        Assert.Equal("open", call.Str("status"));
        Assert.Equal(80, call.Int("confidence"));
        Assert.Equal(user.Id, call.GetProperty("author").Int("userId"));
        Assert.Equal(0, call.Int("agreeCount"));

        // It appears in the match thread as a post of kind "call" with the Call attached.
        var thread = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/thread")).Body;
        Assert.Equal(call.Long("threadId"), thread.Long("id"));
        var post = (await Api.GetJson($"/api/v1/social/threads/{thread.Long("id")}/posts")).Body.GetProperty("items")[0];
        Assert.Equal("call", post.Str("kind"));
        Assert.Equal("Chiefs to win", post.Str("body"));
        Assert.Equal(call.Long("id"), post.GetProperty("call").Long("id"));

        // Post and Call are both in the thread's chain, which verifies.
        var keys = Api.Services.GetService(typeof(IntegrityKeys)) as IntegrityKeys;
        var chain = await ((LedgerReader)Api.Services.GetService(typeof(LedgerReader))!).ChainAsync(Chains.Thread(thread.Long("id")));
        Assert.Equal(["post", "call"], chain.Select(e => e.RecordType));
        Assert.True(ChainVerifier.Verify(Chains.Thread(thread.Long("id")), chain, keys!.Signing).Ok);
    }

    [SkippableFact]
    public async Task Reasoning_becomes_the_post_body_and_every_template_works()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var user = await db.NewUserAsync();
        var call = (await MakeCall(user, fixture.Id, reasoning: "Pirates have no striker")).Expect(HttpStatusCode.Created).Body;
        Assert.Equal("Pirates have no striker", call.Str("reasoning"));
        Assert.Equal("Pirates have no striker", await db.ScalarAsync<string>("SELECT body FROM social.posts WHERE id = $1", call.Long("postId")));

        (await MakeCall(user, fixture.Id, "btts", new { pick = "yes" }, 50)).Expect(HttpStatusCode.Created);
        var goals = (await MakeCall(user, fixture.Id, "total_goals", new { line = 2.5, pick = "Under" }, 100)).Expect(HttpStatusCode.Created).Body;
        Assert.Equal("2.5", goals.GetProperty("params").Str("line"));
        Assert.Equal("under", goals.GetProperty("params").Str("pick"));
        Assert.Equal("Under 2.5 goals", goals.Str("description"));
        (await MakeCall(user, fixture.Id, "clean_sheet", new { team = "away", pick = "no" }, 65)).Expect(HttpStatusCode.Created);
    }

    [SkippableFact]
    public async Task Bad_calls_are_400_with_every_problem_listed()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var user = await db.NewUserAsync();
        var bad = (await MakeCall(user, fixture.Id, "total_goals", new { line = "7.5", pick = "over" }, 40)).Expect(HttpStatusCode.BadRequest);
        Assert.Equal("invalid_call", bad.Code);
        var errors = bad.Body.GetProperty("errors").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains("'line' must be one of 0.5, 1.5, 2.5, 3.5, 4.5, 5.5.", errors);
        Assert.Contains("'confidence' must be between 50 and 100.", errors);
        Assert.Equal("invalid_call", (await MakeCall(user, fixture.Id, "first_scorer")).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("invalid_call", (await MakeCall(user, fixture.Id, confidence: 101)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("invalid_text", (await MakeCall(user, fixture.Id, reasoning: new string('x', 1001))).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("fixture_not_found", (await MakeCall(user, 2147483000)).Expect(HttpStatusCode.NotFound).Code);
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM social.calls WHERE author_id = $1", user.Id));
    }

    [SkippableFact]
    public async Task One_call_per_person_per_fixture_per_template()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var user = await db.NewUserAsync();
        (await MakeCall(user, fixture.Id)).Expect(HttpStatusCode.Created);
        Assert.Equal("call_exists", (await MakeCall(user, fixture.Id, parameters: new { pick = "away" })).Expect(HttpStatusCode.Conflict).Code);

        var racer = await db.NewUserAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(() => MakeCall(racer, fixture.Id, parameters: new { pick = i % 2 == 0 ? "home" : "away" }))));
        Assert.Single(results, r => r.Status == HttpStatusCode.Created);
        Assert.All(results.Where(r => r.Status != HttpStatusCode.Created), r => Assert.Equal("call_exists", r.Code));
    }

    [SkippableFact]
    public async Task Calls_after_kickoff_are_refused_by_the_api_and_the_trigger()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var started = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddMinutes(-1), state: 2);
        var noKickoff = await db.NewFixtureAsync(null);
        var user = await db.NewUserAsync();
        Assert.Equal("call_locked", (await MakeCall(user, started.Id)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("no_kickoff_time", (await MakeCall(user, noKickoff.Id)).Expect(HttpStatusCode.Conflict).Code);

        // A client with the API's database role going around the API: the trigger still refuses.
        await using var conn = new NpgsqlConnection(db.Db.ApiConnectionString);
        await conn.OpenAsync();
        var postId = await db.ScalarAsync<long>("SELECT id FROM social.posts ORDER BY id DESC LIMIT 1");
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO social.calls (post_id, author_id, fixture_id, template, params, confidence, locks_at, created_at, content_hash, signature, key_id, ledger_seq)
            SELECT $1, $2, f.id, 'btts', '{"pick":"yes"}', 60, f.starting_at, clock_timestamp(), $3, $4, 'k', (SELECT max(seq) FROM social.ledger)
            FROM football.fixtures f WHERE f.id = $5
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = postId });
        cmd.Parameters.Add(new NpgsqlParameter { Value = user.Id });
        cmd.Parameters.Add(new NpgsqlParameter { Value = new byte[32] });
        cmd.Parameters.Add(new NpgsqlParameter { Value = new byte[64] });
        cmd.Parameters.Add(new NpgsqlParameter { Value = started.Id });
        var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
        Assert.Equal("23514", ex.SqlState);
        Assert.Contains("kicked off", ex.MessageText);
    }

    [SkippableFact]
    public async Task Calls_can_never_be_edited()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var user = await db.NewUserAsync();
        var call = (await MakeCall(user, fixture.Id)).Body;
        Assert.Equal("not_editable", (await Api.PatchJson($"/api/v1/social/posts/{call.Long("postId")}", new { body = "Pirates to win" }, user.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("not_votable", (await Api.PutJson($"/api/v1/social/posts/{call.Long("postId")}/vote", new { up = true }, user.Token)).Expect(HttpStatusCode.Conflict).Code);
        await using var conn = new NpgsqlConnection(db.Db.ApiConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"UPDATE social.calls SET confidence = 100 WHERE id = {call.Long("id")}", conn);
        Assert.Equal("42501", (await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync())).SqlState);
    }

    [SkippableFact]
    public async Task Votes_are_once_before_lock_and_never_on_your_own_call()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var author = await db.NewUserAsync();
        var fan = await db.NewUserAsync();
        var fan2 = await db.NewUserAsync();
        var callId = (await MakeCall(author, fixture.Id)).Body.Long("id");

        var voted = (await Api.PutJson($"/api/v1/social/calls/{callId}/vote", new { side = "disagree", userId = author.Id }, fan.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(1, voted.Int("disagreeCount"));
        Assert.Equal("disagree", voted.Str("myVote"));
        Assert.Equal(fan.Id, await db.ScalarAsync<int>("SELECT user_id FROM social.call_votes WHERE call_id = $1", callId));
        (await Api.PutJson($"/api/v1/social/calls/{callId}/vote", new { side = "Agree" }, fan2.Token)).Expect(HttpStatusCode.OK);

        Assert.Equal("already_voted", (await Api.PutJson($"/api/v1/social/calls/{callId}/vote", new { side = "agree" }, fan.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("own_call", (await Api.PutJson($"/api/v1/social/calls/{callId}/vote", new { side = "agree" }, author.Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("invalid_request", (await Api.PutJson($"/api/v1/social/calls/{callId}/vote", new { side = "maybe" }, fan.Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("call_not_found", (await Api.PutJson("/api/v1/social/calls/999999999/vote", new { side = "agree" }, fan.Token)).Expect(HttpStatusCode.NotFound).Code);

        var view = (await Api.GetJson($"/api/v1/social/calls/{callId}", fan2.Token)).Body;
        Assert.Equal((1, 1, "agree"), (view.Int("agreeCount"), view.Int("disagreeCount"), view.Str("myVote")));
    }

    [SkippableFact]
    public async Task Votes_lock_at_kickoff()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddSeconds(4));
        var author = await db.NewUserAsync();
        var callId = (await MakeCall(author, fixture.Id)).Expect(HttpStatusCode.Created).Body.Long("id");
        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.Equal("call_locked", (await Api.PutJson($"/api/v1/social/calls/{callId}/vote", new { side = "agree" }, (await db.NewUserAsync()).Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("call_locked", (await MakeCall(await db.NewUserAsync(), fixture.Id)).Expect(HttpStatusCode.Conflict).Code);
    }

    [SkippableFact]
    public async Task A_calls_stored_hash_recomputes_from_its_row_including_jsonb_params()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var user = await db.NewUserAsync();
        var callId = (await MakeCall(user, fixture.Id, "total_goals", new { pick = "over", line = "3.5" })).Expect(HttpStatusCode.Created).Body.Long("id");

        await using var conn = new NpgsqlConnection(db.Db.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT c.id, c.post_id, c.author_id, c.fixture_id, c.template, c.params::text, c.confidence, c.locks_at, c.created_at, c.content_hash, l.content_hash
            FROM social.calls c JOIN social.ledger l ON l.seq = c.ledger_seq WHERE c.id = $1
            """, conn);
        cmd.Parameters.Add(new NpgsqlParameter { Value = callId });
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        var record = Records.Call(r.GetInt64(0), r.GetInt64(1), r.GetInt32(2), r.GetInt32(3), r.GetString(4), CallReader.ParseParams(r.GetString(5)),
            r.GetInt16(6), r.GetFieldValue<DateTimeOffset>(7), r.GetFieldValue<DateTimeOffset>(8));
        Assert.Equal((byte[])r[9], record.Hash());
        Assert.Equal((byte[])r[10], record.Hash());
    }

    [SkippableFact]
    public async Task Fixture_and_user_call_lists()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var a = await db.NewUserAsync();
        var b = await db.NewUserAsync();
        var popular = (await MakeCall(a, fixture.Id)).Body.Long("id");
        var contrarian = (await MakeCall(b, fixture.Id, parameters: new { pick = "draw" })).Body.Long("id");
        for (var i = 0; i < 2; i++)
        {
            var voter = await db.NewUserAsync();
            await Api.PutJson($"/api/v1/social/calls/{contrarian}/vote", new { side = "disagree" }, voter.Token);
            await Api.PutJson($"/api/v1/social/calls/{popular}/vote", new { side = "agree" }, voter.Token);
        }

        var newest = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/calls")).Expect(HttpStatusCode.OK).Body.GetProperty("items");
        Assert.Equal([contrarian, popular], newest.EnumerateArray().Select(c => c.Long("id")));
        var byContrarian = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/calls?sort=contrarian")).Body.GetProperty("items");
        Assert.Equal(contrarian, byContrarian[0].Long("id"));

        var mine = (await Api.GetJson($"/api/v1/social/users/{a.Id}/calls?status=open")).Expect(HttpStatusCode.OK).Body.GetProperty("items");
        Assert.Equal([popular], mine.EnumerateArray().Select(c => c.Long("id")));
        Assert.Empty((await Api.GetJson($"/api/v1/social/users/{a.Id}/calls?status=won")).Body.GetProperty("items").EnumerateArray());
        Assert.Equal("invalid_request", (await Api.GetJson($"/api/v1/social/users/{a.Id}/calls?status=pending")).Expect(HttpStatusCode.BadRequest).Code);
    }

    [SkippableFact]
    public async Task Calls_are_rate_limited()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var templates = new (string T, object P)[] { ("match_result", new { pick = "home" }), ("btts", new { pick = "yes" }), ("total_goals", new { line = "1.5", pick = "over" }), ("clean_sheet", new { team = "home", pick = "yes" }) };
        var made = 0;
        for (var f = 0; made < 10; f++)
        {
            var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
            foreach (var (t, p) in templates.Take(Math.Min(4, 10 - made)))
            {
                (await MakeCall(user, fixture.Id, t, p)).Expect(HttpStatusCode.Created);
                made++;
            }
        }
        var last = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        Assert.Equal("rate_limited", (await MakeCall(user, last.Id)).Expect(HttpStatusCode.TooManyRequests).Code);
    }
}
