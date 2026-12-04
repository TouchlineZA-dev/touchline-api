using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Touchline.Api.Social.Data;
using Touchline.Social.Core;
using Touchline.Social.Core.Calls;
using Touchline.Social.Core.Football;
using Touchline.Social.Core.Insight;

namespace Touchline.Api.Social.Services.Insight;

/// <summary>A team's stats over its last N finished matches (all venues) and at this venue only (home for the home team, away for the away team).</summary>
public sealed record TeamStatsView(int? TeamId, string Name, TeamStats All, TeamStats Venue);

/// <summary>
/// GET /fixtures/{id}/stats. Plain football stats from finished matches before this one; every metric carries its sample
/// size. headToHead is from the home team's side. notes say when events are missing for some matches.
/// </summary>
public sealed record MatchStatsView(int FixtureId, int Last, TeamStatsView Home, TeamStatsView Away, TeamStats HeadToHead, IReadOnlyList<string> Notes, string Info);

/// <summary>The match stats panel (023): goals, both teams scoring, totals, clean sheets, goal times and cards. Cached 5 minutes.</summary>
public sealed class MatchStatsService(Db db, FootballFacts football, IMemoryCache cache, IOptions<SocialRules> rules, TimeProvider time)
{
    private SocialRules Rules => rules.Value;

    public async Task<MatchStatsView> GetAsync(int fixtureId, int? last, CancellationToken ct)
    {
        var n = last ?? MatchStats.DefaultLast;
        if (n < 1 || n > MatchStats.MaxLast) throw ApiProblem.BadRequest("invalid_request", $"last must be between 1 and {MatchStats.MaxLast}.");
        return (await cache.GetOrCreateAsync($"social:stats:{fixtureId}:{n}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(Math.Max(1, Rules.StatsCacheMinutes));
            return await BuildAsync(fixtureId, n, ct);
        }))!;
    }

    private async Task<MatchStatsView> BuildAsync(int fixtureId, int n, CancellationToken ct)
    {
        var fixture = await football.GetAsync(fixtureId, ct) ?? throw ApiProblem.NotFound("fixture_not_found", "There's no fixture with that id.");
        var before = fixture.Kickoff ?? time.GetUtcNow();
        async Task<TeamStats> For(int? teamId, string venue) =>
            teamId is null ? MatchStats.Compute([]) : MatchStats.Compute(await MatchesAsync(teamId.Value, null, venue, before, n, ct));
        var home = new TeamStatsView(fixture.HomeTeamId, fixture.HomeName, await For(fixture.HomeTeamId, "all"), await For(fixture.HomeTeamId, "home"));
        var away = new TeamStatsView(fixture.AwayTeamId, fixture.AwayName, await For(fixture.AwayTeamId, "all"), await For(fixture.AwayTeamId, "away"));
        var h2h = fixture.HomeTeamId is { } h && fixture.AwayTeamId is { } a ? MatchStats.Compute(await MatchesAsync(h, a, "all", before, n, ct)) : MatchStats.Compute([]);

        var notes = new List<string>();
        foreach (var (label, stats) in new[] { (fixture.HomeName, home.All), (fixture.AwayName, away.All), ("Head to head", h2h) })
        {
            if (stats.Matches > 0 && stats.MatchesWithoutEvents == stats.Matches)
                notes.Add($"{label}: no match events, so first-half goals, goal times and cards aren't shown.");
            else if (stats.MatchesWithoutEvents > 0)
                notes.Add($"{label}: {stats.MatchesWithoutEvents} of {stats.Matches} matches have no events, so goal times and cards use fewer matches.");
        }
        return new MatchStatsView(fixtureId, n, home, away, h2h, notes, MatchStats.InfoLine);
    }

    /// <summary>
    /// The team's last <paramref name="n"/> finished matches before <paramref name="before"/>, newest first: full time
    /// (state 5) with both scores, judged like Calls (awarded, void and not-played results are left out). With
    /// <paramref name="opponentId"/>, only meetings with that team.
    /// </summary>
    private async Task<List<StatsMatch>> MatchesAsync(int teamId, int? opponentId, string venue, DateTimeOffset before, int n, CancellationToken ct)
    {
        var rows = await db.QueryAsync("""
            SELECT f.id, f.home_team_id, f.away_team_id, f.home_score, f.away_score, f.state_id, f.starting_at
            FROM football.fixtures f
            WHERE f.state_id = @fullTime AND f.home_score IS NOT NULL AND f.away_score IS NOT NULL AND f.starting_at IS NOT NULL AND f.starting_at < @before
              AND CASE @venue WHEN 'home' THEN f.home_team_id = @teamId WHEN 'away' THEN f.away_team_id = @teamId
                              ELSE @teamId IN (f.home_team_id, f.away_team_id) END
              AND (@opponentId::integer IS NULL OR @opponentId::integer IN (f.home_team_id, f.away_team_id))
            ORDER BY f.starting_at DESC, f.id DESC
            LIMIT 60
            """, new { teamId, opponentId, venue, before, fullTime = MatchStates.FullTime },
            r => (Id: r.Get<int>("id"), Home: r.Get<int>("home_team_id"), HomeScore: r.Get<short>("home_score"), AwayScore: r.Get<short>("away_score"),
                State: r.Opt<short>("state_id"), Kickoff: r.Opt<DateTimeOffset>("starting_at")), ct);
        var now = time.GetUtcNow();
        var picked = rows.Where(r => MatchOutcome.Of(new FixtureResult(r.State, r.HomeScore, r.AwayScore, r.Kickoff), now, Rules) is { } o && o != MatchOutcome.Void)
            .Take(n).ToList();
        if (picked.Count == 0) return [];

        var ids = picked.Select(p => p.Id).ToArray();
        var events = await db.QueryAsync("""
            SELECT e.fixture_id, e.type_id, e.team_id, e.minute
            FROM football.match_events e
            WHERE e.fixture_id = ANY(@ids) AND COALESCE(e.rescinded, false) = false AND e.withdrawn_at IS NULL
            """, new { ids }, r => (Fixture: r.Get<int>("fixture_id"), Type: r.Get<short>("type_id"), Team: r.Opt<int>("team_id"), Minute: r.Opt<short>("minute")), ct);
        var byFixture = events.ToLookup(e => e.Fixture);
        short[] goalTypes = [EventTypes.Goal, EventTypes.OwnGoal, EventTypes.PenaltyScored];
        short[] cardTypes = [EventTypes.YellowCard, EventTypes.RedCard, EventTypes.SecondYellowRed];
        return picked.Select(p =>
        {
            var isHome = p.Home == teamId;
            var ev = byFixture[p.Id].ToList();
            return new StatsMatch(p.Id, isHome ? p.HomeScore : p.AwayScore, isHome ? p.AwayScore : p.HomeScore, ev.Count > 0,
                ev.Where(e => goalTypes.Contains(e.Type) && e.Minute is not null).Select(e => (int)e.Minute!.Value).ToList(),
                ev.Count(e => cardTypes.Contains(e.Type) && e.Team == teamId));
        }).ToList();
    }
}
