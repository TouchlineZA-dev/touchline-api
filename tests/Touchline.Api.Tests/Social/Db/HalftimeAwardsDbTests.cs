using System.Net;
using System.Text.Json;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>
/// Migration 023 end to end: the half-time switch and its snapshot, Touchline Man of the Match / Man of the Weekend, the
/// hall of fame and the match stats panel (against a hand-calculated seeded example).
/// </summary>
[Collection(DbCollection.Name)]
public sealed class HalftimeAwardsDbTests(PostgresFixture db)
{
    private SocialApiFactory Api => db.Api;

    private static readonly Dictionary<string, string?> ShortCache = new() { ["Social:InsightCacheSeconds"] = "1" };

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

    private Task Event(int fixtureId, int? teamId, short type, short minute, long? player = null, long? related = null, string? name = null, bool rescinded = false) =>
        db.ExecAsync("""
            INSERT INTO football.match_events (sportmonks_event_id, fixture_id, team_id, sportmonks_player_id, sportmonks_related_player_id, player_name, type_id, minute, rescinded)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            """, (long)PostgresFixture.Next() * 10 + Random.Shared.Next(10), fixtureId, teamId, player, related, name, type, minute, rescinded);

    private Task Lineup(int fixtureId, int teamId, long player, string name, short type, short jersey) =>
        db.ExecAsync("""
            INSERT INTO football.player_lineups (sportmonks_lineup_id, fixture_id, team_id, sportmonks_player_id, player_name, jersey_number, type_id)
            VALUES ($1, $2, $3, $4, $5, $6, $7)
            """, (long)PostgresFixture.Next() * 10 + Random.Shared.Next(10), fixtureId, teamId, player, name, jersey, type);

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

    private static long NewPlayerId() => (long)PostgresFixture.Next() * 100;

    private static Task<Http.Result> Switch(SocialApiFactory api, int fixtureId, string pick, string reason, string token) =>
        api.PutJson($"/api/v1/social/fixtures/{fixtureId}/pick/halftime", new { pick, reason }, token);

    // ---- Half-time switch ------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task Fans_switch_once_at_halftime_with_a_reason_and_the_picture_is_frozen_when_the_window_closes()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var api = db.CreateApi(settings: ShortCache);
        var season = await db.NewSeasonAsync(current: false);
        var kickoff = DateTimeOffset.UtcNow.AddSeconds(6);
        var fixture = await db.NewFixtureAsync(kickoff, home: "Chiefs", away: "Pirates", seasonId: season);
        var url = $"/api/v1/social/fixtures/{fixture.Id}";
        var fans = await OldUsers(10);
        for (var i = 0; i < 10; i++) (await api.PutJson($"{url}/pick", new { pick = i < 6 ? "home" : i < 8 ? "draw" : "away" }, fans[i].Token)).Expect(HttpStatusCode.OK);
        var newbie = await db.NewUserAsync();   // too new to count
        (await api.PutJson($"{url}/pick", new { pick = "home" }, newbie.Token)).Expect(HttpStatusCode.OK);
        var nonPicker = await db.NewUserAsync();
        // fans[9] gets muted (a hate term in a post) after picking.
        var thread = (await api.PostJson("/api/v1/social/threads", new { title = "Mute thread", body = "fine" }, nonPicker.Token)).Body.GetProperty("thread").Long("id");
        (await api.PostJson($"/api/v1/social/threads/{thread}/posts", new { body = PostgresFixture.BlockedTerm }, fans[9].Token)).Expect(HttpStatusCode.BadRequest);
        await WaitUntil(kickoff);

        await db.ExecAsync("UPDATE football.fixtures SET state_id = 2 WHERE id = $1", fixture.Id);
        Assert.Equal("not_halftime", (await Switch(api, fixture.Id, "draw", "Pirates look sharper today", fans[0].Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.True((await api.GetJson(url + "/insight")).Body.IsNull("halftime"));   // not at half-time yet

        // Half-time, 1-0, Pirates down to ten. An overturned goal isn't a key event.
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 3, home_score = 1, away_score = 0 WHERE id = $1", fixture.Id);
        await Event(fixture.Id, fixture.HomeTeamId, 14, 23, name: "Zz Striker");
        await Event(fixture.Id, fixture.AwayTeamId, 20, 38, name: "Zz Defender");
        await Event(fixture.Id, fixture.AwayTeamId, 14, 41, name: "Zz Offside", rescinded: true);

        var first = (await Switch(api, fixture.Id, " DRAW ", "Pirates are down to ten men", fans[0].Token)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(("home", "draw"), (first.Str("from"), first.Str("to")));
        (await Switch(api, fixture.Id, "draw", "Chiefs have gone very quiet", fans[1].Token)).Expect(HttpStatusCode.OK);
        var third = (await Switch(api, fixture.Id, "home", "Ten men won't hold on here", fans[8].Token)).Expect(HttpStatusCode.OK).Body;
        (await Switch(api, fixture.Id, "away", "Just a feeling about this one", newbie.Token)).Expect(HttpStatusCode.OK);   // stored, not counted

        Assert.Equal("already_switched", (await Switch(api, fixture.Id, "away", "Changed my mind again now", fans[0].Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("no_prematch_pick", (await Switch(api, fixture.Id, "home", "I never picked but here I am", nonPicker.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("same_pick", (await Switch(api, fixture.Id, "home", "Sticking with the same pick", fans[2].Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("invalid_text", (await Switch(api, fixture.Id, "draw", "too short", fans[2].Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("invalid_text", (await Switch(api, fixture.Id, "draw", new string('x', 281), fans[2].Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("keep_it_clean", (await Switch(api, fixture.Id, "draw", $"what a {PostgresFixture.SwearTerm} game", fans[2].Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("muted", (await Switch(api, fixture.Id, "home", "The muted fan tries to switch", fans[9].Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("invalid_request", (await Switch(api, fixture.Id, "win", "Not a real pick at all", fans[2].Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("token_missing", (await api.PutJson($"{url}/pick/halftime", new { pick = "home", reason = "No token here at all" })).Expect(HttpStatusCode.Unauthorized).Code);

        // The auto-posts in the match thread; upvote one so it leads the reasons.
        var threadId = (await api.GetJson($"{url}/thread", fans[0].Token)).Expect(HttpStatusCode.OK).Body.Long("id");
        var switchPosts = (await api.GetJson($"/api/v1/social/threads/{threadId}/posts?pageSize=50")).Body.GetProperty("items").EnumerateArray()
            .Where(p => p.Str("kind") == "switch").ToList();
        Assert.Equal(4, switchPosts.Count);
        Assert.Contains(switchPosts, p => p.Str("body") == "Switched Chiefs → Draw: Pirates are down to ten men");
        foreach (var voter in fans.Take(2)) (await api.PutJson($"/api/v1/social/posts/{third.Long("postId")}/vote", new { up = true }, voter.Token)).Expect(HttpStatusCode.OK);
        Assert.Equal("not_removable", (await Http.Read(await api.ClientWithToken(fans[8].Token).DeleteAsync($"/api/v1/social/posts/{third.Long("postId")}"))).Expect(HttpStatusCode.Conflict).Code);

        await Task.Delay(1200);   // upvotes don't clear the (1-second, in this test) insight cache
        var live = (await api.GetJson(url + "/insight", fans[0].Token)).Expect(HttpStatusCode.OK).Body.GetProperty("halftime");
        Assert.True(live.Bool("open"));
        Assert.Equal((6, 2, 2, 10), (live.GetProperty("before").Int("home"), live.GetProperty("before").Int("draw"), live.GetProperty("before").Int("away"),
            live.GetProperty("before").Int("countedTotal")));
        Assert.Equal((5, 4, 1), (live.GetProperty("after").Int("home"), live.GetProperty("after").Int("draw"), live.GetProperty("after").Int("away")));
        Assert.Equal((50, 40, 10), (live.GetProperty("after").Int("homePct"), live.GetProperty("after").Int("drawPct"), live.GetProperty("after").Int("awayPct")));
        Assert.Equal((3, 30), (live.Int("switched"), live.Int("switchedPct")));
        Assert.Equal([("home", "draw", 2), ("away", "home", 1)], live.GetProperty("flows").EnumerateArray().Select(f => (f.Str("from")!, f.Str("to")!, f.Int("count"))));
        var events = live.GetProperty("keyEvents").EnumerateArray().ToList();
        Assert.Equal([("goal", 23, "Zz Striker", "Chiefs"), ("red_card", 38, "Zz Defender", "Pirates")],
            events.Select(e => (e.Str("kind")!, e.Int("minute"), e.Str("playerName")!, e.Str("teamName")!)));
        Assert.Equal(third.Long("postId"), live.GetProperty("topReasons")[0].Long("postId"));
        Assert.Equal(3, live.GetProperty("topReasons").GetArrayLength());
        Assert.Equal(("home", "draw"), (live.GetProperty("mySwitch").Str("from"), live.GetProperty("mySwitch").Str("to")));
        Assert.False(live.Bool("canSwitch"));
        Assert.True((await api.GetJson(url + "/insight", fans[2].Token)).Body.GetProperty("halftime").Bool("canSwitch"));
        Assert.False((await api.GetJson(url + "/insight", nonPicker.Token)).Body.GetProperty("halftime").Bool("canSwitch"));

        var switchId = await db.ScalarAsync<long>("SELECT id FROM social.pick_switches WHERE fixture_id = $1 AND user_id = $2", fixture.Id, fans[0].Id);
        Assert.True((await api.GetJson($"/api/v1/social/integrity/records/pick_switch/{switchId}")).Expect(HttpStatusCode.OK).Body.Bool("ok"));

        // The second half starts: the window closes and the picture is frozen (signed).
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 22 WHERE id = $1", fixture.Id);
        await Task.Delay(1200);
        var frozen = (await api.GetJson(url + "/insight")).Body.GetProperty("halftime");
        Assert.False(frozen.Bool("open"));
        var snapshotId = frozen.Long("snapshotId");
        Assert.Equal((1, 0), (frozen.Int("homeScore"), frozen.Int("awayScore")));
        Assert.Equal((5, 4, 1), (frozen.GetProperty("after").Int("home"), frozen.GetProperty("after").Int("draw"), frozen.GetProperty("after").Int("away")));
        Assert.True((await api.GetJson($"/api/v1/social/integrity/records/halftime_snapshot/{snapshotId}")).Expect(HttpStatusCode.OK).Body.Bool("ok"));
        Assert.Equal("not_halftime", (await Switch(api, fixture.Id, "away", "Too late for this switch now", fans[3].Token)).Expect(HttpStatusCode.Conflict).Code);
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("UPDATE social.halftime_snapshots SET switched = 0 WHERE fixture_id = $1", fixture.Id));
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("DELETE FROM social.pick_switches WHERE fixture_id = $1", fixture.Id));
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.halftime_snapshots WHERE fixture_id = $1", fixture.Id));

        // Full time 2-1: switchers 1 of 3 right (33%), stickers 4 of 7 (57%).
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 5, home_score = 2, away_score = 1 WHERE id = $1", fixture.Id);
        await Task.Delay(1200);
        var done = (await api.GetJson(url + "/insight")).Body;
        Assert.Equal((33, 57), (done.GetProperty("halftime").Int("switchersRightPct"), done.GetProperty("halftime").Int("stickersRightPct")));
        Assert.Equal(60, done.GetProperty("result").Int("fansCalledItPct"));

        // The half-time fans are scored as a source: after 5/4/1 and a home win, Brier 0.5² + 0.4² + 0.1² = 0.42.
        var record = (await api.GetJson($"/api/v1/social/insight/track-record?season={season}")).Expect(HttpStatusCode.OK).Body;
        var ht = record.GetProperty("sources").EnumerateArray().Single(s => s.Str("name") == "halftimeFans");
        Assert.Equal((1, 0.42m, 1m), (ht.Int("matches"), ht.GetProperty("brier").GetDecimal(), ht.GetProperty("hitRate").GetDecimal()));
    }

    [SkippableFact]
    public async Task The_halftime_window_closes_after_the_time_cap()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var api = db.CreateApi(settings: new Dictionary<string, string?> { ["Social:HalftimeWindowMinutes"] = "0", ["Social:InsightCacheSeconds"] = "1" });
        var kickoff = DateTimeOffset.UtcNow.AddSeconds(4);
        var fixture = await db.NewFixtureAsync(kickoff);
        var fan = (await OldUsers(1))[0];
        (await api.PutJson($"/api/v1/social/fixtures/{fixture.Id}/pick", new { pick = "home" }, fan.Token)).Expect(HttpStatusCode.OK);
        await WaitUntil(kickoff);
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 3, home_score = 0, away_score = 0 WHERE id = $1", fixture.Id);
        Assert.Equal("not_halftime", (await Switch(api, fixture.Id, "away", "Window is already closed", fan.Token)).Expect(HttpStatusCode.Conflict).Code);
        var ht = (await api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/insight")).Body.GetProperty("halftime");
        Assert.False(ht.Bool("open"));
        Assert.False(ht.IsNull("snapshotId"));
        Assert.Equal((0, 0), (ht.Int("homeScore"), ht.Int("awayScore")));
    }

    // ---- Man of the Match ------------------------------------------------------------------------------------------

    private async Task<(TestFixture Fixture, long A, long B, long C, long D, long E, long F)> MotmFixture(short state = 5)
    {
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(-3), state: state, homeScore: 2, awayScore: 1, home: "Chiefs", away: "Pirates");
        var b = NewPlayerId();
        var (pa, pb, pc, pd, pe, pf) = (b + 1, b + 2, b + 3, b + 4, b + 5, b + 6);
        await db.ExecAsync("INSERT INTO football.players (sportmonks_player_id, display_name, image_path) VALUES ($1, 'Zz Alpha', 'https://img.example.invalid/a.png')", pa);
        await Lineup(fixture.Id, fixture.HomeTeamId, pa, "A. Alpha", 11, 9);
        await Lineup(fixture.Id, fixture.HomeTeamId, pb, "B. Bravo", 11, 8);
        await Lineup(fixture.Id, fixture.HomeTeamId, pc, "C. Charlie", 12, 14);   // comes on
        await Lineup(fixture.Id, fixture.HomeTeamId, pd, "D. Delta", 12, 20);     // stays on the bench
        await Lineup(fixture.Id, fixture.AwayTeamId, pe, "E. Echo", 11, 4);
        await Lineup(fixture.Id, fixture.AwayTeamId, pf, "F. Foxtrot", 11, 5);
        await Event(fixture.Id, fixture.HomeTeamId, 14, 30, pa, pb, "A. Alpha");   // goal, assist B
        await Event(fixture.Id, fixture.HomeTeamId, 18, 70, pc, pb, "C. Charlie"); // C on for B
        await Event(fixture.Id, fixture.AwayTeamId, 19, 40, pe, null, "E. Echo");
        await Event(fixture.Id, fixture.AwayTeamId, 20, 80, pf, null, "F. Foxtrot");
        return (fixture, pa, pb, pc, pd, pe, pf);
    }

    [SkippableFact]
    public async Task Man_of_the_match_candidates_votes_close_and_ties()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var (fixture, a, b, c, d, e, f) = await MotmFixture();
        var url = $"/api/v1/social/fixtures/{fixture.Id}/motm";

        var view = (await Api.GetJson(url)).Expect(HttpStatusCode.OK).Body;
        Assert.True(view.Bool("available"));
        Assert.True(view.Bool("open"));
        Assert.Equal(DateTimeOffset.Parse(view.Str("opensAt")!).AddHours(24), DateTimeOffset.Parse(view.Str("closesAt")!));
        Assert.Equal("Stats are for information only. Past results don't guarantee future results.", view.Str("info"));
        var teams = view.GetProperty("teams").EnumerateArray().ToList();
        Assert.Equal(["Chiefs", "Pirates"], teams.Select(t => t.Str("teamName")));
        var home = teams[0].GetProperty("players").EnumerateArray().ToList();
        Assert.Equal([b, a, c], home.Select(p => p.Long("playerId")));   // starters by shirt number, then subs who came on; D never did
        var pa = home.Single(p => p.Long("playerId") == a);
        Assert.Equal(("Zz Alpha", "https://img.example.invalid/a.png", 1, 0), (pa.Str("name"), pa.Str("imageUrl"), pa.Int("goals"), pa.Int("assists")));
        Assert.Equal(1, home.Single(p => p.Long("playerId") == b).Int("assists"));
        Assert.False(home.Single(p => p.Long("playerId") == c).Bool("starter"));
        var away = teams[1].GetProperty("players").EnumerateArray().ToList();
        Assert.Equal((1, 0), (away[0].Int("yellowCards"), away[0].Int("redCards")));
        Assert.Equal(1, away[1].Int("redCards"));
        Assert.True(pa.IsNull("votes"));

        var voters = await OldUsers(7);
        Assert.Equal("invalid_player", (await Api.PutJson(url, new { playerId = d }, voters[0].Token)).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("invalid_request", (await Api.PutJson(url, new { }, voters[0].Token)).Expect(HttpStatusCode.BadRequest).Code);
        (await Api.PutJson(url, new { playerId = f }, voters[0].Token)).Expect(HttpStatusCode.OK);   // changed below: the latest counts
        var picks = new[] { a, a, a, e, e, e, b };
        for (var i = 0; i < 7; i++) (await Api.PutJson(url, new { playerId = picks[i] }, voters[i].Token)).Expect(HttpStatusCode.OK);
        var newbie = await db.NewUserAsync();
        (await Api.PutJson(url, new { playerId = f }, newbie.Token)).Expect(HttpStatusCode.OK);   // not counted

        var mine = (await Api.GetJson(url, voters[0].Token)).Body;
        Assert.True(mine.Bool("showResults"));
        Assert.Equal(a, mine.Long("myVote"));
        Assert.Equal((8, 7), (mine.Int("totalVotes"), mine.Int("countedTotal")));
        var votes = mine.GetProperty("teams").EnumerateArray().SelectMany(t => t.GetProperty("players").EnumerateArray()).ToDictionary(p => p.Long("playerId"), p => (p.Int("votes"), p.Int("pct")));
        Assert.Equal((3, 43), votes[a]);
        Assert.Equal((3, 43), votes[e]);
        Assert.Equal((1, 14), votes[b]);
        Assert.Equal((0, 0), votes[f]);
        Assert.False((await Api.GetJson(url, (await db.NewUserAsync()).Token)).Body.Bool("showResults"));   // not voted: no percentages

        var voteId = await db.ScalarAsync<long>("SELECT max(id) FROM social.motm_votes WHERE fixture_id = $1", fixture.Id);
        Assert.True((await Api.GetJson($"/api/v1/social/integrity/records/motm_vote/{voteId}")).Expect(HttpStatusCode.OK).Body.Bool("ok"));

        // Voting closes (0 hours): a tie is shared.
        var closer = db.CreateApi(settings: new Dictionary<string, string?> { ["Social:MotmHours"] = "0" });
        var closed = (await closer.GetJson(url)).Expect(HttpStatusCode.OK).Body;
        Assert.False(closed.Bool("open"));
        Assert.True(closed.Bool("showResults"));
        var result = closed.GetProperty("result");
        Assert.Equal([a, e], result.GetProperty("winners").EnumerateArray().Select(w => w.Long("playerId")));
        Assert.Equal([(a, 43), (e, 43), (b, 14)], result.GetProperty("top3").EnumerateArray().Select(w => (w.Long("playerId"), w.Int("pct"))));
        Assert.True((await Api.GetJson($"/api/v1/social/integrity/records/motm_result/{result.Long("resultId")}")).Expect(HttpStatusCode.OK).Body.Bool("ok"));
        Assert.Equal("motm_closed", (await Api.PutJson(url, new { playerId = b }, voters[6].Token)).Expect(HttpStatusCode.Conflict).Code);
        await Assert.ThrowsAnyAsync<Npgsql.PostgresException>(() => db.ExecAsync("UPDATE social.motm_results SET total_votes = 0 WHERE fixture_id = $1", fixture.Id));
    }

    [SkippableFact]
    public async Task Man_of_the_match_needs_full_time_and_lineups()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var (live, a, _, _, _, _, _) = await MotmFixture(state: 2);
        var notYet = (await Api.GetJson($"/api/v1/social/fixtures/{live.Id}/motm")).Expect(HttpStatusCode.OK).Body;
        Assert.False(notYet.Bool("open"));
        Assert.True(notYet.IsNull("opensAt"));
        Assert.Equal("motm_not_open", (await Api.PutJson($"/api/v1/social/fixtures/{live.Id}/motm", new { playerId = a }, user.Token)).Expect(HttpStatusCode.Conflict).Code);

        var noLineups = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(-3), state: 5, homeScore: 0, awayScore: 0);
        var none = (await Api.GetJson($"/api/v1/social/fixtures/{noLineups.Id}/motm")).Expect(HttpStatusCode.OK).Body;
        Assert.False(none.Bool("available"));
        Assert.Empty(none.GetProperty("teams").EnumerateArray());
        Assert.Equal("motm_unavailable", (await Api.PutJson($"/api/v1/social/fixtures/{noLineups.Id}/motm", new { playerId = 1 }, user.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("fixture_not_found", (await Api.GetJson("/api/v1/social/fixtures/2147483000/motm")).Expect(HttpStatusCode.NotFound).Code);
    }

    // ---- Man of the Weekend and the hall of fame --------------------------------------------------------------------

    [SkippableFact]
    public async Task Man_of_the_weekend_opens_when_the_round_is_decided_and_feeds_the_hall_of_fame()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var season = await db.NewSeasonAsync(current: false);
        var gw = await db.ScalarAsync<int>("""
            INSERT INTO app.gameweeks (name, start_date, end_date, season_id, number) VALUES ('Round 1', current_date - 2, current_date, $1, 1) RETURNING id
            """, season);
        var f1 = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(-5), state: 5, homeScore: 1, awayScore: 0, home: "Sundowns", away: "Arrows", seasonId: season);
        var f2 = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(-4), state: 5, homeScore: 0, awayScore: 2, home: "Stellies", away: "Galaxy", seasonId: season);
        foreach (var f in new[] { f1, f2 })
            await db.ExecAsync("INSERT INTO app.fixture_gameweek_assignments (fixture_id, gameweek_id, reason) VALUES ($1, $2, 'test')", f.Id, gw);
        var b = NewPlayerId();
        var (p1, p2, p3, p4) = (b + 1, b + 2, b + 3, b + 4);
        await Lineup(f1.Id, f1.HomeTeamId, p1, "P. One", 11, 10);
        await Lineup(f1.Id, f1.AwayTeamId, p2, "P. Two", 11, 11);
        await Lineup(f2.Id, f2.AwayTeamId, p3, "P. Three", 11, 7);
        await Lineup(f2.Id, f2.HomeTeamId, p4, "P. Four", 11, 6);
        var voters = await OldUsers(4);
        foreach (var v in voters.Take(2))
        {
            (await Api.PutJson($"/api/v1/social/fixtures/{f1.Id}/motm", new { playerId = p1 }, v.Token)).Expect(HttpStatusCode.OK);
            (await Api.PutJson($"/api/v1/social/fixtures/{f2.Id}/motm", new { playerId = p3 }, v.Token)).Expect(HttpStatusCode.OK);
        }
        var url = $"/api/v1/social/gameweeks/{gw}/motw";

        // Not every Man of the Match vote has closed: opens 72 hours after the last full time.
        var waiting = (await Api.GetJson(url)).Expect(HttpStatusCode.OK).Body;
        Assert.False(waiting.Bool("open"));
        Assert.False(waiting.Bool("available"));
        Assert.Equal("motw_not_open", (await Api.PutJson(url, new { playerId = p1 }, voters[0].Token)).Expect(HttpStatusCode.Conflict).Code);
        var capped = db.CreateApi(settings: new Dictionary<string, string?> { ["Social:MotwMaxWaitHours"] = "0" });
        Assert.Equal("motw_unavailable", (await capped.PutJson(url, new { playerId = p1 }, voters[0].Token)).Expect(HttpStatusCode.Conflict).Code);

        // Both Man of the Match votes close: Man of the Weekend opens with the two winners.
        var motmCloser = db.CreateApi(settings: new Dictionary<string, string?> { ["Social:MotmHours"] = "0" });
        foreach (var f in new[] { f1, f2 }) (await motmCloser.GetJson($"/api/v1/social/fixtures/{f.Id}/motm")).Expect(HttpStatusCode.OK);
        var open = (await Api.GetJson(url, voters[0].Token)).Expect(HttpStatusCode.OK).Body;
        Assert.True(open.Bool("open"));
        Assert.Equal(("Round 1", 1), (open.Str("gameweekName"), open.Int("number")));
        var candidates = open.GetProperty("candidates").EnumerateArray().ToList();
        Assert.Equal(new HashSet<long> { p1, p3 }, candidates.Select(c => c.Long("playerId")).ToHashSet());
        Assert.Equal(f2.Id, candidates.Single(c => c.Long("playerId") == p3).Int("fixtureId"));
        Assert.Equal("invalid_player", (await Api.PutJson(url, new { playerId = p2 }, voters[0].Token)).Expect(HttpStatusCode.BadRequest).Code);
        foreach (var v in voters.Take(3)) (await Api.PutJson(url, new { playerId = p3 }, v.Token)).Expect(HttpStatusCode.OK);
        var mine = (await Api.PutJson(url, new { playerId = p1 }, voters[3].Token)).Expect(HttpStatusCode.OK).Body;
        Assert.True(mine.Bool("showResults"));
        Assert.Equal((3, 75), mine.GetProperty("candidates").EnumerateArray().Where(c => c.Long("playerId") == p3).Select(c => (c.Int("votes"), c.Int("pct"))).Single());

        var motwCloser = db.CreateApi(settings: new Dictionary<string, string?> { ["Social:MotwHours"] = "0" });
        var closed = (await motwCloser.GetJson(url)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal([p3], closed.GetProperty("result").GetProperty("winners").EnumerateArray().Select(w => w.Long("playerId")));
        Assert.True((await Api.GetJson($"/api/v1/social/integrity/records/motw_result/{closed.GetProperty("result").Long("resultId")}")).Expect(HttpStatusCode.OK).Body.Bool("ok"));
        Assert.Equal("motw_closed", (await Api.PutJson(url, new { playerId = p1 }, voters[0].Token)).Expect(HttpStatusCode.Conflict).Code);
        var motwVote = await db.ScalarAsync<long>("SELECT max(id) FROM social.motw_votes WHERE gameweek_id = $1", gw);
        Assert.True((await Api.GetJson($"/api/v1/social/integrity/records/motw_vote/{motwVote}")).Expect(HttpStatusCode.OK).Body.Bool("ok"));

        var fame = (await Api.GetJson($"/api/v1/social/awards?season={season}")).Expect(HttpStatusCode.OK).Body;
        var winners = fame.GetProperty("winners").EnumerateArray().Select(w => (w.Str("award")!, w.Long("playerId"))).ToList();
        Assert.Equal(3, winners.Count);
        Assert.Contains(("motm", p1), winners);
        Assert.Contains(("motm", p3), winners);
        Assert.Contains(("motw", p3), winners);
        var top = fame.GetProperty("players")[0];
        Assert.Equal((p3, 1, 1), (top.Long("playerId"), top.Int("motm"), top.Int("motw")));
        Assert.Equal("gameweek_not_found", (await Api.GetJson("/api/v1/social/gameweeks/2147483000/motw")).Expect(HttpStatusCode.NotFound).Code);
    }

    // ---- Match stats ------------------------------------------------------------------------------------------------

    private static (decimal Value, int Sample) V(JsonElement stats, string name) =>
        (stats.GetProperty(name).GetProperty("value").GetDecimal(), stats.GetProperty(name).GetProperty("sample").GetInt32());

    [SkippableFact]
    public async Task Match_stats_match_the_hand_calculated_example()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var h = await db.NewTeamAsync("Stats Home");
        var a = await db.NewTeamAsync("Stats Away");
        var x = await db.NewTeamAsync("Stats X");
        var y = await db.NewTeamAsync("Stats Y");
        var z = await db.NewTeamAsync("Stats Z");
        var now = DateTimeOffset.UtcNow;
        var m1 = await InsertFixture(h, x, now.AddDays(-10), 5, 2, 1);   // home, events
        var m2 = await InsertFixture(y, h, now.AddDays(-20), 5, 0, 0);   // away, events (cards only)
        await InsertFixture(h, z, now.AddDays(-30), 5, 3, 0);             // home, no events
        await InsertFixture(a, h, now.AddDays(-40), 5, 1, 1);             // the meeting, no events
        await InsertFixture(h, z, now.AddDays(-5), 14, 3, 0);             // awarded: left out
        await InsertFixture(x, h, now.AddDays(-15), 7, 2, 1);             // after extra time: left out
        await Event(m1, h, 14, 10);
        await Event(m1, x, 14, 50);
        await Event(m1, h, 14, 80);
        await Event(m1, h, 14, 85, rescinded: true);   // overturned: not a goal
        await Event(m1, h, 19, 30);
        await Event(m1, x, 19, 31);                    // the opponent's card
        await Event(m2, h, 19, 20);
        await Event(m2, h, 20, 70);
        var target = await InsertFixture(h, a, now.AddDays(1), 1, null, null);

        var body = (await Api.GetJson($"/api/v1/social/fixtures/{target}/stats")).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(10, body.Int("last"));
        Assert.Equal("Stats are for information only. Past results don't guarantee future results.", body.Str("info"));

        var all = body.GetProperty("home").GetProperty("all");
        Assert.Equal(4, all.Int("matches"));
        Assert.Equal((1.5m, 4), V(all, "avgGoalsFor"));
        Assert.Equal((0.5m, 4), V(all, "avgGoalsAgainst"));
        Assert.Equal((50m, 4), V(all, "bttsPct"));
        Assert.Equal((75m, 4), V(all, "over15Pct"));
        Assert.Equal((50m, 4), V(all, "over25Pct"));
        Assert.Equal((0m, 4), V(all, "over35Pct"));
        Assert.Equal((50m, 4), V(all, "cleanSheetPct"));
        Assert.Equal((25m, 4), V(all, "failedToScorePct"));
        Assert.Equal((33m, 2), V(all, "firstHalfGoalsPct"));
        Assert.Equal((1.5m, 2), V(all, "avgCards"));
        Assert.Equal([1, 0, 0, 1, 0, 1], all.GetProperty("goalsByBand").EnumerateArray().Select(g => g.Int("goals")));
        Assert.Equal(2, all.Int("matchesWithoutEvents"));
        Assert.True(all.Bool("eventsMissing"));

        var venue = body.GetProperty("home").GetProperty("venue");   // home matches only: m1, the 3-0
        Assert.Equal(2, venue.Int("matches"));
        Assert.Equal((2.5m, 2), V(venue, "avgGoalsFor"));
        Assert.Equal((100m, 2), V(venue, "over25Pct"));
        Assert.Equal((50m, 2), V(venue, "cleanSheetPct"));
        Assert.Equal((1m, 1), V(venue, "avgCards"));

        var awayAll = body.GetProperty("away").GetProperty("all");
        Assert.Equal(1, awayAll.Int("matches"));
        Assert.Equal((100m, 1), V(awayAll, "bttsPct"));
        Assert.True(awayAll.IsNull("firstHalfGoalsPct"));   // no events: omitted
        Assert.True(awayAll.IsNull("goalsByBand"));
        Assert.True(awayAll.IsNull("avgCards"));
        var awayVenue = body.GetProperty("away").GetProperty("venue");
        Assert.Equal(0, awayVenue.Int("matches"));
        Assert.True(awayVenue.IsNull("avgGoalsFor"));

        var h2h = body.GetProperty("headToHead");
        Assert.Equal(1, h2h.Int("matches"));
        Assert.Equal((1m, 1), V(h2h, "avgGoalsFor"));
        Assert.Equal((100m, 1), V(h2h, "bttsPct"));
        var notes = body.GetProperty("notes").EnumerateArray().Select(n => n.GetString()!).ToList();
        Assert.Contains(notes, n => n.StartsWith("Stats Home: 2 of 4 matches have no events", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.StartsWith("Stats Away: no match events", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.StartsWith("Head to head: no match events", StringComparison.Ordinal));

        var one = (await Api.GetJson($"/api/v1/social/fixtures/{target}/stats?last=1")).Expect(HttpStatusCode.OK).Body;
        Assert.Equal((2m, 1), V(one.GetProperty("home").GetProperty("all"), "avgGoalsFor"));   // m1 only
        Assert.Equal("invalid_request", (await Api.GetJson($"/api/v1/social/fixtures/{target}/stats?last=0")).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("invalid_request", (await Api.GetJson($"/api/v1/social/fixtures/{target}/stats?last=21")).Expect(HttpStatusCode.BadRequest).Code);
        Assert.Equal("fixture_not_found", (await Api.GetJson("/api/v1/social/fixtures/2147483000/stats")).Expect(HttpStatusCode.NotFound).Code);
    }
}
