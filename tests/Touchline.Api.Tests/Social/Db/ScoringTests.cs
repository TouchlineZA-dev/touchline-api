using System.Net;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>
/// Resolution, scoring, leaderboard and reputation. Calls can only be made before kickoff and only resolved after it
/// (both enforced by the database clock), so the test waits a few seconds once for a real kickoff to pass.
/// </summary>
[Collection(DbCollection.Name)]
public sealed class ScoringTests(PostgresFixture db)
{
    private SocialApiFactory Api => db.Api;

    private async Task<long> Call(TestUser user, int fixtureId, string template, object parameters, int confidence) =>
        (await Api.PostJson("/api/v1/social/calls", new { fixtureId, template, @params = parameters, confidence }, user.Token))
            .Expect(HttpStatusCode.Created).Body.Long("id");

    private async Task Vote(long callId, string side) =>
        (await Api.PutJson($"/api/v1/social/calls/{callId}/vote", new { side }, (await db.NewUserAsync()).Token)).Expect(HttpStatusCode.OK);

    private async Task<(string Status, decimal? Points, int? Agree, int? Disagree, string? Detail)> Row(long callId)
    {
        await using var conn = new Npgsql.NpgsqlConnection(db.Db.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand("SELECT status, points, agree_count, disagree_count, outcome_detail FROM social.calls WHERE id = $1", conn);
        cmd.Parameters.Add(new Npgsql.NpgsqlParameter { Value = callId });
        await using var r = await cmd.ExecuteReaderAsync();
        await r.ReadAsync();
        return (r.GetString(0), r.IsDBNull(1) ? null : r.GetDecimal(1), r.IsDBNull(2) ? null : r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt32(3),
            r.IsDBNull(4) ? null : r.GetString(4));
    }

    private async Task<Http.Result> ResolveNow(TestUser moderator) => await Api.PostJson("/api/v1/social/admin/resolve-now", null, moderator.Token);

    [SkippableFact]
    public async Task Calls_are_verified_resolved_scored_once_and_ranked()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var kickoff = DateTimeOffset.UtcNow.AddSeconds(10);
        var match = await db.NewFixtureAsync(kickoff, home: "Chiefs", away: "Pirates");
        var cupTie = await db.NewFixtureAsync(kickoff, home: "Sundowns", away: "Arrows");
        var otherSeason = await db.NewSeasonAsync(current: false);
        var friendly = await db.NewFixtureAsync(kickoff, seasonId: otherSeason);
        var club = await db.NewTeamAsync("Test club " + PostgresFixture.Next());
        var moderator = await db.NewUserAsync(isAdmin: true);

        var a = await db.NewUserAsync(favouriteClubId: club);
        var b = await db.NewUserAsync(favouriteClubId: club);
        var c = await db.NewUserAsync(favouriteClubId: club);
        var d = await db.NewUserAsync(favouriteClubId: club);
        var tamperer = await db.NewUserAsync(favouriteClubId: club);

        var aCall = await Call(a, match.Id, "match_result", new { pick = "home" }, 80);              // right; 1 agree, 3 disagree
        var bCall = await Call(b, match.Id, "match_result", new { pick = "away" }, 60);              // wrong
        var cCall = await Call(c, match.Id, "btts", new { pick = "yes" }, 100);                      // right, no votes
        var dCall = await Call(d, match.Id, "total_goals", new { line = "2.5", pick = "under" }, 50); // wrong: 3 goals
        var tampered = await Call(tamperer, match.Id, "match_result", new { pick = "draw" }, 50);
        var voided = await Call(a, cupTie.Id, "match_result", new { pick = "home" }, 90);            // extra time
        var friendlyCall = await Call(a, friendly.Id, "match_result", new { pick = "draw" }, 50);    // right, other season
        await Vote(aCall, "agree");
        for (var i = 0; i < 3; i++) await Vote(aCall, "disagree");

        var wait = kickoff - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(1);
        if (wait > TimeSpan.Zero) await Task.Delay(wait);

        // Kicked off but still being played: nothing is resolved.
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 2 WHERE id = ANY($1)", new[] { match.Id, cupTie.Id, friendly.Id });
        (await ResolveNow(moderator)).Expect(HttpStatusCode.OK);
        Assert.All(await Task.WhenAll(new[] { aCall, bCall, cCall, dCall, voided, friendlyCall }.Select(Row)), r => Assert.Equal("open", r.Status));

        // Someone with owner access rewrites a Call's pick, bypassing the guard trigger.
        await db.ExecAsync($$"""
            ALTER TABLE social.calls DISABLE TRIGGER trg_guard;
            UPDATE social.calls SET params = '{"pick":"home"}' WHERE id = {{tampered}};
            ALTER TABLE social.calls ENABLE TRIGGER trg_guard;
            """);

        await db.ExecAsync("UPDATE football.fixtures SET state_id = 5, home_score = 2, away_score = 1 WHERE id = $1", match.Id);
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 7, home_score = 3, away_score = 2 WHERE id = $1", cupTie.Id);
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 5, home_score = 0, away_score = 0 WHERE id = $1", friendly.Id);
        var pass = (await ResolveNow(moderator)).Expect(HttpStatusCode.OK).Body;
        Assert.True(pass.Int("resolved") >= 6);
        Assert.True(pass.Int("integrityFailures") >= 1);

        Assert.Equal(("won", 14.00m, 1, 3, "final_score 2-1"), await Row(aCall));      // 10 × 1.75 × 0.80
        Assert.Equal(("lost", -6.00m, 0, 0, "final_score 2-1"), await Row(bCall));
        Assert.Equal(("won", 10.00m, 0, 0, "final_score 2-1"), await Row(cCall));
        Assert.Equal(("lost", -5.00m, 0, 0, "final_score 2-1"), await Row(dCall));
        Assert.Equal(("void", 0.00m, 0, 0, "went_to_extra_time"), await Row(voided));
        Assert.Equal("won", (await Row(friendlyCall)).Status);
        // The tampered Call is never scored, and /health counts it.
        Assert.Equal("open", (await Row(tampered)).Status);
        var health = (await Api.GetJson("/api/v1/social/health")).Body;
        Assert.True(health.GetProperty("integrity").Int("integrityFailures") >= 1);

        // A second pass changes nothing.
        var before = await Task.WhenAll(new[] { aCall, bCall, cCall, dCall, voided }.Select(Row));
        (await ResolveNow(moderator)).Expect(HttpStatusCode.OK);
        Assert.Equal(before, await Task.WhenAll(new[] { aCall, bCall, cCall, dCall, voided }.Select(Row)));
        var api = (await Api.GetJson($"/api/v1/social/calls/{aCall}")).Body;
        Assert.Equal((14.00m, "won"), (api.GetProperty("points").GetDecimal(), api.Str("status")));

        // Leaderboards for this club's fans: season leaves out the other season's Call; week includes it.
        var season = (await Api.GetJson($"/api/v1/social/leaderboard?period=season&clubId={club}")).Expect(HttpStatusCode.OK).Body.GetProperty("items");
        Assert.Equal([a.Id, c.Id, d.Id, b.Id], season.EnumerateArray().Select(r => r.Int("userId")));
        Assert.Equal([1, 2, 3, 4], season.EnumerateArray().Select(r => r.Int("rank")));
        Assert.Equal(14.00m, season[0].GetProperty("score").GetDecimal());
        Assert.Equal((1, 0, 1), (season[0].Int("won"), season[0].Int("lost"), season[0].Int("void")));
        Assert.Equal("rookie", season[0].Str("tier"));
        Assert.True(season[0].IsNull("accuracy"));

        var week = (await Api.GetJson($"/api/v1/social/leaderboard?period=week&clubId={club}")).Body.GetProperty("items");
        Assert.Equal(19.00m, week[0].GetProperty("score").GetDecimal());   // 14 + 5 from the other season's fixture

        var reputation = (await Api.GetJson($"/api/v1/social/users/{a.Id}/reputation")).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(14.00m, reputation.GetProperty("season").GetProperty("score").GetDecimal());
        Assert.Equal(19.00m, reputation.GetProperty("allTime").GetProperty("score").GetDecimal());
        Assert.Equal(2, reputation.GetProperty("allTime").Int("won"));
        Assert.Equal(a.Username, (await Api.GetJson("/api/v1/social/me/reputation", a.Token)).Expect(HttpStatusCode.OK).Body.Str("username"));
    }

    [SkippableFact]
    public async Task Only_moderators_can_resolve_now()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        Assert.Equal("not_moderator", (await ResolveNow(await db.NewUserAsync())).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("token_missing", (await Api.PostJson("/api/v1/social/admin/resolve-now", null)).Expect(HttpStatusCode.Unauthorized).Code);

        var listed = await db.NewUserAsync();
        await db.ExecAsync("INSERT INTO social.moderators (user_id, granted_by) VALUES ($1, 'test')", listed.Id);
        (await ResolveNow(listed)).Expect(HttpStatusCode.OK);
    }

    [SkippableFact]
    public async Task Leaderboard_inputs_are_checked()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        Assert.Equal("invalid_request", (await Api.GetJson("/api/v1/social/leaderboard?period=month")).Expect(HttpStatusCode.BadRequest).Code);
        (await Api.GetJson("/api/v1/social/leaderboard")).Expect(HttpStatusCode.OK);
        Assert.Equal("user_not_found", (await Api.GetJson("/api/v1/social/users/2147483000/reputation")).Expect(HttpStatusCode.NotFound).Code);
        Assert.Equal("profile_required", (await Api.GetJson("/api/v1/social/me/reputation", db.Tokens.Create(Guid.NewGuid(), null))).Expect(HttpStatusCode.Forbidden).Code);
    }
}
