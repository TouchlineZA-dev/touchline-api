using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Touchline.Api.Social.Services.Insight;
using Touchline.Api.Tests.Social.Support;
using Touchline.Social.Core.Insight;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>A prediction source for tests: always the same shares. Shows a new source plugs in with one registration.</summary>
public sealed class FixedTestSource : IPredictionSource
{
    public string Name => "test";
    public string Label => "Test source";
    public Task<Shares?> SharesAsync(FixtureFacts fixture, CancellationToken ct) => Task.FromResult<Shares?>(new Shares(0.7m, 0.2m, 0.1m));
}

/// <summary>Match Insight end to end (migration 022): picks, the fake-account guard, the kickoff snapshot, callers, h2h/form and track record.</summary>
[Collection(DbCollection.Name)]
public sealed class InsightDbTests(PostgresFixture db)
{
    private SocialApiFactory Api => db.Api;

    /// <summary>Insight is cached for a few seconds; tests that change results use an instance with a 1-second cache.</summary>
    private static readonly Dictionary<string, string?> ShortCache = new() { ["Social:InsightCacheSeconds"] = "1" };

    private static Task<Http.Result> Pick(SocialApiFactory api, int fixtureId, string pick, string? token) =>
        api.PutJson($"/api/v1/social/fixtures/{fixtureId}/pick", new { pick }, token);

    /// <summary>Users whose accounts are old enough for their picks to count publicly.</summary>
    private async Task<List<TestUser>> OldUsers(int n)
    {
        var users = new List<TestUser>();
        for (var i = 0; i < n; i++) users.Add(await db.NewUserAsync());
        await db.ExecAsync("UPDATE app.users SET created_at = now() - interval '3 days' WHERE id = ANY($1)", users.Select(u => u.Id).ToArray());
        return users;
    }

    private static async Task WaitUntil(DateTimeOffset at)
    {
        var wait = at - DateTimeOffset.UtcNow + TimeSpan.FromMilliseconds(500);
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
    }

    private async Task<int> InsertFixture(int homeId, int awayId, DateTimeOffset kickoff, short state, short? hs, short? aws, int? seasonId = null)
    {
        var season = seasonId ?? await db.ScalarAsync<int>("SELECT COALESCE(max(id), 0) FROM football.seasons WHERE is_current");
        if (season == 0) season = await db.NewSeasonAsync();
        var competition = await db.ScalarAsync<int>("SELECT competition_id FROM football.seasons WHERE id = $1", season);
        return await db.ScalarAsync<int>("""
            INSERT INTO football.fixtures (sportmonks_fixture_id, competition_id, season_id, home_team_id, away_team_id, starting_at, state_id, home_score, away_score)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9) RETURNING id
            """, (long)PostgresFixture.Next(), competition, season, homeId, awayId, kickoff.UtcDateTime, state, hs, aws);
    }

    [SkippableFact]
    public async Task Picks_are_validated()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var upcoming = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var started = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddMinutes(-5), state: 2);
        var noKickoff = await db.NewFixtureAsync(null);

        Assert.Equal("token_missing", (await Pick(Api, upcoming.Id, "home", null)).Expect(HttpStatusCode.Unauthorized).Code);
        Assert.Equal("invalid_request", (await Pick(Api, upcoming.Id, "win", user.Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("invalid_request", (await Api.PutJson($"/api/v1/social/fixtures/{upcoming.Id}/pick", new { }, user.Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("fixture_not_found", (await Pick(Api, 2147483000, "home", user.Token)).Expect(HttpStatusCode.NotFound).Code);
        Assert.Equal("no_kickoff_time", (await Pick(Api, noKickoff.Id, "home", user.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("pick_locked", (await Pick(Api, started.Id, "home", user.Token)).Expect(HttpStatusCode.Conflict).Code);

        var ok = (await Pick(Api, upcoming.Id, " HOME ", user.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal("home", ok.Str("pick"));
        Assert.Equal("home", ok.GetProperty("insight").GetProperty("picks").Str("myPick"));
        Assert.Equal("fixture_not_found", (await Api.GetJson("/api/v1/social/fixtures/2147483000/insight")).Expect(HttpStatusCode.NotFound).Code);

        // The database refuses a pick after kickoff even if the API's check were bypassed.
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync(
            "INSERT INTO social.match_picks (fixture_id, user_id, pick, created_at, content_hash, signature, key_id, ledger_seq) VALUES ($1, $2, 'home', now(), 'x', 'x', 'k', 1)",
            started.Id, user.Id));
    }

    [SkippableFact]
    public async Task Picks_change_until_kickoff_count_only_old_accounts_and_show_only_to_pickers()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var api = db.CreateApi(settings: ShortCache);
        var fans = await OldUsers(10);
        var picks = new[] { "home", "home", "home", "home", "home", "draw", "draw", "draw", "away" };
        for (var i = 0; i < 9; i++) (await Pick(api, fixture.Id, picks[i], fans[i].Token)).Expect(HttpStatusCode.OK);

        // A brand-new account's pick is stored but doesn't count publicly (the fake-account guard).
        var newbie = await db.NewUserAsync();
        var newPick = (await Pick(api, fixture.Id, "away", newbie.Token)).Expect(HttpStatusCode.OK).Body.GetProperty("insight").GetProperty("picks");
        Assert.Equal((10, 9), (newPick.Int("total"), newPick.Int("countedTotal")));
        Assert.True(newPick.Bool("notEnoughPicks"));
        Assert.True(newPick.IsNull("homePct"));   // under 10 counted: nobody sees the split

        var tenth = (await Pick(api, fixture.Id, "away", fans[9].Token)).Expect(HttpStatusCode.OK).Body.GetProperty("insight").GetProperty("picks");
        Assert.False(tenth.Bool("notEnoughPicks"));
        Assert.Equal((5, 3, 2), (tenth.Int("home"), tenth.Int("draw"), tenth.Int("away")));
        Assert.Equal((50, 30, 20), (tenth.Int("homePct"), tenth.Int("drawPct"), tenth.Int("awayPct")));
        Assert.False(tenth.Bool("locked"));

        // Before kickoff, fans who haven't picked (and visitors) see the totals but not the split.
        foreach (var token in new[] { null, (await db.NewUserAsync()).Token })
        {
            var p = (await api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/insight", token)).Expect(HttpStatusCode.OK).Body.GetProperty("picks");
            Assert.Equal(11, p.Int("total"));
            Assert.True(p.IsNull("homePct"));
            Assert.True(p.IsNull("home"));
            Assert.True(p.IsNull("myPick"));
        }

        // Changing a pick: the latest counts, the earlier signed row stays.
        var changed = (await Pick(api, fixture.Id, "away", fans[0].Token)).Expect(HttpStatusCode.OK).Body.GetProperty("insight").GetProperty("picks");
        Assert.Equal((4, 3, 3), (changed.Int("home"), changed.Int("draw"), changed.Int("away")));
        Assert.Equal("away", changed.Str("myPick"));
        Assert.Equal(12L, await db.ScalarAsync<long>("SELECT count(*) FROM social.match_picks WHERE fixture_id = $1", fixture.Id));
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("UPDATE social.match_picks SET pick = 'home' WHERE fixture_id = $1", fixture.Id));
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("DELETE FROM social.match_picks WHERE fixture_id = $1", fixture.Id));

        var pickId = await db.ScalarAsync<long>("SELECT max(id) FROM social.match_picks WHERE fixture_id = $1", fixture.Id);
        Assert.True((await api.GetJson($"/api/v1/social/integrity/records/match_pick/{pickId}")).Expect(HttpStatusCode.OK).Body.Bool("ok"));

        Assert.Equal(11, (await api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/insight")).Body.GetProperty("buzz").Int("fans"));
    }

    [SkippableFact]
    public async Task The_account_age_guard_follows_the_setting()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var api = db.CreateApi(settings: new Dictionary<string, string?> { ["Social:PickMinAccountAgeHours"] = "0" });
        var user = await db.NewUserAsync();
        var p = (await Pick(api, fixture.Id, "draw", user.Token)).Expect(HttpStatusCode.OK).Body.GetProperty("insight").GetProperty("picks");
        Assert.Equal((1, 1), (p.Int("total"), p.Int("countedTotal")));
    }

    [SkippableFact]
    public async Task Muted_fans_can_still_pick_and_picks_are_rate_limited()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        var user = await db.NewUserAsync();
        var thread = (await Api.PostJson("/api/v1/social/threads", new { title = "Mute me", body = "fine" }, user.Token)).Expect(HttpStatusCode.Created).Body.GetProperty("thread").Long("id");
        (await Api.PostJson($"/api/v1/social/threads/{thread}/posts", new { body = PostgresFixture.BlockedTerm }, user.Token)).Expect(HttpStatusCode.BadRequest);
        Assert.Equal("muted", (await Api.PostJson($"/api/v1/social/threads/{thread}/posts", new { body = "hello" }, user.Token)).Expect(HttpStatusCode.Forbidden).Code);

        for (var i = 0; i < 10; i++) (await Pick(Api, fixture.Id, i % 2 == 0 ? "home" : "away", user.Token)).Expect(HttpStatusCode.OK);
        Assert.Equal("rate_limited", (await Pick(Api, fixture.Id, "draw", user.Token)).Expect(HttpStatusCode.TooManyRequests).Code);
    }

    [SkippableFact]
    public async Task At_kickoff_picks_freeze_into_a_signed_snapshot_that_everyone_sees()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var kickoff = DateTimeOffset.UtcNow.AddSeconds(6);
        var fixture = await db.NewFixtureAsync(kickoff);
        var api = db.CreateApi(settings: ShortCache);
        var fans = await OldUsers(10);
        for (var i = 0; i < 10; i++) (await Pick(api, fixture.Id, i < 6 ? "home" : i < 8 ? "draw" : "away", fans[i].Token)).Expect(HttpStatusCode.OK);
        var before = (await api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/insight")).Body;
        Assert.False(before.Bool("fromSnapshot"));
        Assert.True(before.GetProperty("picks").IsNull("homePct"));

        await WaitUntil(kickoff);
        Assert.Equal("pick_locked", (await Pick(api, fixture.Id, "away", fans[0].Token)).Expect(HttpStatusCode.Conflict).Code);

        var after = (await api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/insight")).Expect(HttpStatusCode.OK).Body;
        Assert.True(after.Bool("fromSnapshot"));
        var p = after.GetProperty("picks");
        Assert.True(p.Bool("locked"));
        Assert.Equal((60, 20, 20), (p.Int("homePct"), p.Int("drawPct"), p.Int("awayPct")));   // everyone sees it now
        var snapshotId = after.Long("snapshotId");
        Assert.True((await api.GetJson($"/api/v1/social/integrity/records/pick_snapshot/{snapshotId}")).Expect(HttpStatusCode.OK).Body.Bool("ok"));

        // Frozen: one snapshot however often it's read, and the row can't change.
        for (var i = 0; i < 3; i++) await api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/insight");
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.pick_snapshots WHERE fixture_id = $1", fixture.Id));
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("UPDATE social.pick_snapshots SET home = 0 WHERE fixture_id = $1", fixture.Id));
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("DELETE FROM social.pick_snapshots WHERE fixture_id = $1", fixture.Id));
        var sources = await db.ScalarAsync<string>("SELECT sources::text FROM social.pick_snapshots WHERE fixture_id = $1", fixture.Id);
        Assert.Contains("\"fans\": \"0.6000/0.2000/0.2000\"", sources);
        Assert.Contains("\"stats\"", sources);

        // After full time: the result and how many counted fans called it.
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 5, home_score = 2, away_score = 0 WHERE id = $1", fixture.Id);
        await Task.Delay(1200);
        var result = (await api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/insight")).Body.GetProperty("result");
        Assert.Equal(("home", 60), (result.Str("outcome"), result.Int("fansCalledItPct")));
    }

    [SkippableFact]
    public async Task The_background_pass_takes_snapshots_for_kicked_off_fixtures()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var kickoff = DateTimeOffset.UtcNow.AddSeconds(3);
        var fixture = await db.NewFixtureAsync(kickoff);
        (await Pick(Api, fixture.Id, "home", (await db.NewUserAsync()).Token)).Expect(HttpStatusCode.OK);
        await WaitUntil(kickoff);
        using var scope = Api.Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<InsightService>().SnapshotPassAsync(3, CancellationToken.None) >= 1);
        Assert.Equal((1, 0), (await db.ScalarAsync<int>("SELECT total FROM social.pick_snapshots WHERE fixture_id = $1", fixture.Id),
            await db.ScalarAsync<int>("SELECT counted_total FROM social.pick_snapshots WHERE fixture_id = $1", fixture.Id)));
        await scope.ServiceProvider.GetRequiredService<InsightService>().SnapshotPassAsync(3, CancellationToken.None);   // a second pass adds nothing for it
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.pick_snapshots WHERE fixture_id = $1", fixture.Id));
    }

    [SkippableFact]
    public async Task Top_predictors_are_weighted_by_tier()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        // Low thresholds: one resolved Call makes a Starter, any positive score an Oracle.
        var api = db.CreateApi(settings: new Dictionary<string, string?>
        {
            ["Social:MinResolvedForAccuracy"] = "1", ["Social:CaptainScore"] = "0.5", ["Social:OracleScore"] = "1",
        });
        var moderator = await db.NewUserAsync(isAdmin: true);
        var oracle = await db.NewUserAsync();
        var starter = await db.NewUserAsync();
        var rookie = await db.NewUserAsync();
        Task<Http.Result> Call(TestUser u, int fixtureId, string pick) =>
            api.PostJson("/api/v1/social/calls", new { fixtureId, template = "match_result", @params = new { pick }, confidence = 80 }, u.Token);

        var kickoff = DateTimeOffset.UtcNow.AddSeconds(5);
        var earlier = await db.NewFixtureAsync(kickoff);
        (await Call(oracle, earlier.Id, "home")).Expect(HttpStatusCode.Created);    // right: positive score → Oracle (4)
        (await Call(starter, earlier.Id, "away")).Expect(HttpStatusCode.Created);   // wrong: resolved, negative → Starter (2)
        await WaitUntil(kickoff);
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 5, home_score = 2, away_score = 1 WHERE id = $1", earlier.Id);
        (await api.PostJson("/api/v1/social/admin/resolve-now", null, moderator.Token)).Expect(HttpStatusCode.OK);

        var target = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(1));
        (await Call(oracle, target.Id, "home")).Expect(HttpStatusCode.Created);
        (await Call(starter, target.Id, "away")).Expect(HttpStatusCode.Created);
        (await Call(rookie, target.Id, "draw")).Expect(HttpStatusCode.Created);   // no resolved Calls → Rookie (1)

        // Weights 4 / 1 / 2 of 7: 57.14 / 14.29 / 28.57 → 57 / 14 / 29.
        var callers = (await api.GetJson($"/api/v1/social/fixtures/{target.Id}/insight")).Expect(HttpStatusCode.OK).Body.GetProperty("callers");
        Assert.Equal(3, callers.Int("callCount"));
        Assert.Equal((57, 14, 29), (callers.Int("homePct"), callers.Int("drawPct"), callers.Int("awayPct")));
        Assert.Equal("home", callers.Str("leans"));
        Assert.Equal(3, (await api.GetJson($"/api/v1/social/fixtures/{target.Id}/insight")).Body.GetProperty("buzz").Int("calls"));
    }

    [SkippableFact]
    public async Task Head_to_head_and_form_skip_void_and_awarded_results()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var a = await db.NewTeamAsync("Alpha FC");
        var b = await db.NewTeamAsync("Beta United");
        var c = await db.NewTeamAsync("Gamma City");
        var now = DateTimeOffset.UtcNow;
        var m1 = await InsertFixture(a, b, now.AddDays(-10), 5, 2, 0);   // A W
        var m2 = await InsertFixture(b, a, now.AddDays(-20), 5, 1, 1);   // D
        await InsertFixture(a, b, now.AddDays(-15), 14, 3, 0);            // awarded: void
        await InsertFixture(b, a, now.AddDays(-25), 7, 2, 1);             // extra time: void
        var m5 = await InsertFixture(b, a, now.AddDays(-30), 5, 3, 1);   // A L
        await InsertFixture(a, c, now.AddDays(-5), 5, 0, 1);              // A L (not a meeting)
        await InsertFixture(a, b, now.AddDays(-2), 2, 1, 0);              // still in play: pending, skipped
        var target = await InsertFixture(a, b, now.AddDays(1), 1, null, null);

        var insight = (await Api.GetJson($"/api/v1/social/fixtures/{target}/insight")).Expect(HttpStatusCode.OK).Body;
        var h2h = insight.GetProperty("headToHead");
        Assert.Equal([m1, m2, m5], h2h.GetProperty("meetings").EnumerateArray().Select(m => m.Int("fixtureId")));
        Assert.Equal(["W", "D", "L"], h2h.GetProperty("meetings").EnumerateArray().Select(m => m.Str("result")));
        Assert.Equal((1, 1, 1), (h2h.Int("homeWins"), h2h.Int("draws"), h2h.Int("awayWins")));

        var form = insight.GetProperty("form");
        Assert.Equal(["L", "W", "D", "L"], form.GetProperty("home").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["L", "D", "W"], form.GetProperty("away").EnumerateArray().Select(e => e.GetString()));

        var expected = StatsEstimate.Estimate(["L", "W", "D", "L"], ["L", "D", "W"], 1, 1, 1);
        var pct = PickRules.Percentages((int)Math.Round(expected.Home * 10000), (int)Math.Round(expected.Draw * 10000), (int)Math.Round(expected.Away * 10000));
        var est = insight.GetProperty("statsEstimate");
        Assert.Equal(pct, (est.Int("homePct"), est.Int("drawPct"), est.Int("awayPct")));
        Assert.Equal("Alpha FC", insight.Str("homeTeam"));
    }

    [SkippableFact]
    public async Task A_new_prediction_source_plugs_in_and_the_track_record_scores_it()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var api = db.CreateApi(services: s => s.AddScoped<IPredictionSource, FixedTestSource>());
        var season = await db.NewSeasonAsync(current: false);
        var kickoff = DateTimeOffset.UtcNow.AddSeconds(4);
        var homeWin = await db.NewFixtureAsync(kickoff, seasonId: season);
        var awayWin = await db.NewFixtureAsync(kickoff, seasonId: season);
        var voided = await db.NewFixtureAsync(kickoff, seasonId: season);
        await WaitUntil(kickoff);
        using (var scope = api.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<InsightService>().SnapshotPassAsync(3, CancellationToken.None);
        }
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 5, home_score = 1, away_score = 0 WHERE id = $1", homeWin.Id);
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 5, home_score = 0, away_score = 2 WHERE id = $1", awayWin.Id);
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 7, home_score = 2, away_score = 2 WHERE id = $1", voided.Id);

        var record = (await api.GetJson($"/api/v1/social/insight/track-record?season={season}")).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(2, record.Int("matches"));   // the extra-time match is void and left out
        var test = record.GetProperty("sources").EnumerateArray().Single(s => s.Str("name") == "test");
        Assert.Equal("Test source", test.Str("label"));
        Assert.Equal(2, test.Int("matches"));
        // Home win: 0.3² + 0.2² + 0.1² = 0.14. Away win: 0.7² + 0.2² + 0.9² = 1.34. Mean 0.74; leaned home both times: 1 hit of 2.
        Assert.Equal(0.74m, test.GetProperty("brier").GetDecimal());
        Assert.Equal(0.5m, test.GetProperty("hitRate").GetDecimal());
        var buckets = test.GetProperty("calibration").EnumerateArray().ToList();
        Assert.Equal(10, buckets.Count);
        Assert.Equal((2, 0.5m), (buckets[7].Int("count"), buckets[7].GetProperty("observedRate").GetDecimal()));   // 0.7 twice, happened once
        Assert.Equal((2, 0.5m), (buckets[1].Int("count"), buckets[1].GetProperty("observedRate").GetDecimal()));   // 0.1 (away) twice, happened once
        Assert.Equal((2, 0m), (buckets[2].Int("count"), buckets[2].GetProperty("observedRate").GetDecimal()));     // 0.2 (draw) twice, never
        // The fan source had no picks, so it's in the list with no matches.
        var fans = record.GetProperty("sources").EnumerateArray().Single(s => s.Str("name") == "fans");
        Assert.Equal(0, fans.Int("matches"));
        Assert.True(fans.IsNull("brier"));
        // The default API (no test source) doesn't list it.
        Assert.DoesNotContain((await Api.GetJson($"/api/v1/social/insight/track-record?season={season}")).Body.GetProperty("sources").EnumerateArray(), s => s.Str("name") == "test");
    }
}
