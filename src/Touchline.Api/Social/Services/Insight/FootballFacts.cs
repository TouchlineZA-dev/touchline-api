using Microsoft.Extensions.Options;
using Touchline.Api.Social.Data;
using Touchline.Social.Core;
using Touchline.Social.Core.Calls;
using Touchline.Social.Core.Football;
using Touchline.Social.Core.Insight;

namespace Touchline.Api.Social.Services.Insight;

/// <summary>A fixture as Match Insight needs it.</summary>
public sealed record FixtureFacts(int Id, int CompetitionId, int SeasonId, string? CompetitionName, DateTimeOffset? Kickoff, short? StateId,
    short? HomeScore, short? AwayScore, int? HomeTeamId, int? AwayTeamId, string HomeName, string AwayName)
{
    /// <summary>Picks and Calls lock at kickoff, or as soon as the match is no longer in a not-started state.</summary>
    public bool LockedAt(DateTimeOffset now) => Kickoff is { } k && (now >= k || !MatchStates.IsNotStarted(StateId));

    public FixtureResult Result => new(StateId, HomeScore, AwayScore, Kickoff);
}

/// <summary>A decided meeting, from the point of view of the fixture being looked at.</summary>
public sealed record PastMatch(int FixtureId, DateTimeOffset? Kickoff, int HomeTeamId, int AwayTeamId, string HomeName, string AwayName,
    short HomeScore, short AwayScore, string Outcome);

/// <summary>
/// Reads football.fixtures for Match Insight: the fixture, a team's recent form and the head to head. Only decided
/// matches count (full time with a score); awarded, void and unplayed fixtures are left out, exactly as CallResolver
/// treats them (MatchOutcome).
/// </summary>
public sealed class FootballFacts(Db db, IOptions<SocialRules> rules, TimeProvider time)
{
    public const int RecentCount = 5;

    public async Task<FixtureFacts?> GetAsync(int fixtureId, CancellationToken ct) =>
        await db.SingleAsync("""
            SELECT f.id, f.competition_id, f.season_id, c.name AS competition_name, f.starting_at, f.state_id, f.home_score, f.away_score,
                   f.home_team_id, f.away_team_id, COALESCE(h.name, 'Home') AS home_name, COALESCE(a.name, 'Away') AS away_name
            FROM football.fixtures f
            LEFT JOIN football.competitions c ON c.id = f.competition_id
            LEFT JOIN football.teams h ON h.id = f.home_team_id
            LEFT JOIN football.teams a ON a.id = f.away_team_id
            WHERE f.id = @fixtureId
            """, new { fixtureId }, r => new FixtureFacts(r.Get<int>("id"), r.Get<int>("competition_id"), r.Get<int>("season_id"), r.Get<string?>("competition_name"),
                r.Opt<DateTimeOffset>("starting_at"), r.Opt<short>("state_id"), r.Opt<short>("home_score"), r.Opt<short>("away_score"),
                r.Opt<int>("home_team_id"), r.Opt<int>("away_team_id"), r.Get<string>("home_name"), r.Get<string>("away_name")), ct);

    /// <summary>The team's last decided matches before <paramref name="before"/>, newest first, as W/D/L for that team.</summary>
    public async Task<IReadOnlyList<string>> FormAsync(int? teamId, DateTimeOffset? before, CancellationToken ct)
    {
        if (teamId is null) return [];
        var matches = await PastAsync("@teamId IN (f.home_team_id, f.away_team_id)", new { teamId, before }, ct);
        return matches.Select(m => MatchOutcome.ResultFor(m.Outcome, m.HomeTeamId == teamId)!).Take(RecentCount).ToList();
    }

    /// <summary>The last decided meetings between the two teams before <paramref name="before"/>, newest first.</summary>
    public async Task<IReadOnlyList<PastMatch>> HeadToHeadAsync(int? homeTeamId, int? awayTeamId, DateTimeOffset? before, CancellationToken ct)
    {
        if (homeTeamId is null || awayTeamId is null) return [];
        var matches = await PastAsync(
            "((f.home_team_id = @homeTeamId AND f.away_team_id = @awayTeamId) OR (f.home_team_id = @awayTeamId AND f.away_team_id = @homeTeamId))",
            new { homeTeamId, awayTeamId, before }, ct);
        return matches.Take(RecentCount).ToList();
    }

    /// <summary>W/D/L counts for the fixture's home team over the meetings.</summary>
    public static (int HomeWins, int Draws, int AwayWins) Summary(IReadOnlyList<PastMatch> meetings, int? homeTeamId)
    {
        int home = 0, draws = 0, away = 0;
        foreach (var m in meetings)
        {
            switch (MatchOutcome.ResultFor(m.Outcome, m.HomeTeamId == homeTeamId))
            {
                case "W": home++; break;
                case "D": draws++; break;
                case "L": away++; break;
            }
        }
        return (home, draws, away);
    }

    /// <summary>
    /// Settled fixtures matching <paramref name="where"/>, newest first, keeping only decided ones. A generous window is read
    /// so void ones can be skipped without coming up short.
    /// </summary>
    private async Task<List<PastMatch>> PastAsync(string where, object args, CancellationToken ct)
    {
        var rows = await db.QueryAsync($"""
            SELECT f.id, f.starting_at, f.state_id, f.home_score, f.away_score, f.home_team_id, f.away_team_id,
                   COALESCE(h.name, 'Home') AS home_name, COALESCE(a.name, 'Away') AS away_name
            FROM football.fixtures f
            LEFT JOIN football.teams h ON h.id = f.home_team_id
            LEFT JOIN football.teams a ON a.id = f.away_team_id
            WHERE {where} AND f.starting_at IS NOT NULL AND (@before::timestamptz IS NULL OR f.starting_at < @before::timestamptz)
              AND f.home_team_id IS NOT NULL AND f.away_team_id IS NOT NULL
            ORDER BY f.starting_at DESC, f.id DESC
            LIMIT 40
            """, args, r => (Id: r.Get<int>("id"), Kickoff: r.Opt<DateTimeOffset>("starting_at"), State: r.Opt<short>("state_id"),
                Home: r.Opt<short>("home_score"), Away: r.Opt<short>("away_score"), HomeTeam: r.Get<int>("home_team_id"), AwayTeam: r.Get<int>("away_team_id"),
                HomeName: r.Get<string>("home_name"), AwayName: r.Get<string>("away_name")), ct);
        var now = time.GetUtcNow();
        var decided = new List<PastMatch>();
        foreach (var r in rows)
        {
            var outcome = MatchOutcome.Of(new FixtureResult(r.State, r.Home, r.Away, r.Kickoff), now, rules.Value);
            if (outcome is null or MatchOutcome.Void) continue;
            decided.Add(new PastMatch(r.Id, r.Kickoff, r.HomeTeam, r.AwayTeam, r.HomeName, r.AwayName, r.Home!.Value, r.Away!.Value, outcome));
        }
        return decided;
    }
}
