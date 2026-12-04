using Microsoft.Extensions.Options;
using Touchline.Api.Social.Data;
using Touchline.Social.Core;
using Touchline.Social.Core.Calls;
using Touchline.Social.Core.Insight;
using Touchline.Social.Core.Integrity;
using Touchline.Social.Core.Reputation;

namespace Touchline.Api.Social.Services.Insight;

/// <summary>
/// Something that has a view on who wins a fixture, as home/draw/away shares. The kickoff snapshot and the track record
/// loop over every registered source, so adding a source (for example a future in-house model, docs/social/match-insight.md
/// "Future") is one new class registered in SocialModule. Sources must only use data from before kickoff.
/// </summary>
public interface IPredictionSource
{
    /// <summary>Stable, lowercase name stored in snapshots (e.g. "fans"). Never rename one that's in use.</summary>
    string Name { get; }

    /// <summary>What the app shows (e.g. "Fan picks").</summary>
    string Label { get; }

    /// <summary>The source's shares for the fixture, or null when it has nothing to say.</summary>
    Task<Shares?> SharesAsync(FixtureFacts fixture, CancellationToken ct);
}

/// <summary>Fan picks: the counted split, once there are enough counted picks to mean something.</summary>
public sealed class FanPicksSource(PickCounter picks) : IPredictionSource
{
    public const string SourceName = "fans";

    public string Name => SourceName;

    public string Label => "Fan picks";

    public async Task<Shares?> SharesAsync(FixtureFacts fixture, CancellationToken ct)
    {
        var c = await picks.CountAsync(fixture.Id, ct);
        return c.CountedTotal < PickRules.MinCountedPicks ? null : Shares.FromWeights(c.Home, c.Draw, c.Away);
    }
}

/// <summary>
/// Top predictors: the fixture's match_result Calls, each weighted by its author's season tier (Rookie 1, Starter 2,
/// Captain 3, Oracle 4). Hidden Calls don't count.
/// </summary>
public sealed class TopPredictorsSource(CallerTally callers) : IPredictionSource
{
    public const string SourceName = "callers";

    public string Name => SourceName;

    public string Label => "Top predictors";

    public async Task<Shares?> SharesAsync(FixtureFacts fixture, CancellationToken ct)
    {
        var t = await callers.TallyAsync(fixture.Id, ct);
        return Shares.FromWeights(t.Home, t.Draw, t.Away);
    }
}

/// <summary>The stats estimate: recent form, head to head and home advantage (Core StatsEstimate).</summary>
public sealed class StatsSource(FootballFacts football) : IPredictionSource
{
    public const string SourceName = "stats";

    public string Name => SourceName;

    public string Label => "Stats estimate";

    public async Task<Shares?> SharesAsync(FixtureFacts fixture, CancellationToken ct)
    {
        var homeForm = await football.FormAsync(fixture.HomeTeamId, fixture.Kickoff, ct);
        var awayForm = await football.FormAsync(fixture.AwayTeamId, fixture.Kickoff, ct);
        var meetings = await football.HeadToHeadAsync(fixture.HomeTeamId, fixture.AwayTeamId, fixture.Kickoff, ct);
        var (h, d, a) = FootballFacts.Summary(meetings, fixture.HomeTeamId);
        return StatsEstimate.Estimate(homeForm, awayForm, h, d, a);
    }
}

/// <summary>A fixture's picks: everyone's latest pick, and which of them count publicly.</summary>
public sealed record PickCounts(int Total, int CountedTotal, int Home, int Draw, int Away);

/// <summary>
/// Counts picks: each fan's latest pick, leaving out picks whose signed record failed verification. A pick counts publicly
/// only if the account was at least Social:PickMinAccountAgeHours old when it was made (the fake-account guard).
/// </summary>
public sealed class PickCounter(Db db, SchemaInfo schema, IOptions<SocialRules> rules)
{
    public async Task<PickCounts> CountAsync(int fixtureId, CancellationToken ct)
    {
        var failed = IntegritySql.Failed(await schema.HardeningAsync(ct), RecordTypes.MatchPick, "p.id");
        return (await db.SingleAsync($"""
            WITH latest AS (
                SELECT DISTINCT ON (p.user_id) p.user_id, p.pick,
                       (u.created_at <= p.created_at - make_interval(hours => @minAge)) AS counted
                FROM social.match_picks p JOIN app.users u ON u.id = p.user_id
                WHERE p.fixture_id = @fixtureId AND NOT {failed}
                ORDER BY p.user_id, p.id DESC
            )
            SELECT count(*)::int AS total,
                   count(*) FILTER (WHERE counted)::int AS counted_total,
                   count(*) FILTER (WHERE counted AND pick = 'home')::int AS home,
                   count(*) FILTER (WHERE counted AND pick = 'draw')::int AS draw,
                   count(*) FILTER (WHERE counted AND pick = 'away')::int AS away
            FROM latest
            """, new { fixtureId, minAge = rules.Value.PickMinAccountAgeHours },
            r => new PickCounts(r.Get<int>("total"), r.Get<int>("counted_total"), r.Get<int>("home"), r.Get<int>("draw"), r.Get<int>("away")), ct))!;
    }

    /// <summary>The caller's current pick for the fixture, or null.</summary>
    public Task<string?> MyPickAsync(int fixtureId, int userId, CancellationToken ct) =>
        db.ScalarAsync<string>("SELECT pick FROM social.match_picks WHERE fixture_id = @fixtureId AND user_id = @userId ORDER BY id DESC LIMIT 1",
            new { fixtureId, userId }, ct);
}

/// <summary>Tier-weighted match_result Calls on a fixture.</summary>
public sealed record CallerTallyResult(int CallCount, decimal Home, decimal Draw, decimal Away);

public sealed class CallerTally(Db db, IOptions<SocialRules> rules)
{
    /// <summary>
    /// Every visible match_result Call on the fixture, weighted by its author's tier over Calls resolved this season
    /// (the same record and ladder as the leaderboard).
    /// </summary>
    public async Task<CallerTallyResult> TallyAsync(int fixtureId, CancellationToken ct)
    {
        var rows = await db.QueryAsync("""
            WITH calls AS (
                SELECT c.author_id, c.params ->> 'pick' AS pick
                FROM social.calls c JOIN social.posts p ON p.id = c.post_id JOIN social.threads t ON t.id = p.thread_id
                WHERE c.fixture_id = @fixtureId AND c.template = 'match_result' AND NOT (p.is_hidden OR t.is_hidden)
            ),
            records AS (
                SELECT c.author_id, COALESCE(sum(c.points), 0) AS score,
                       count(*) FILTER (WHERE c.status = 'won')::int AS won,
                       count(*) FILTER (WHERE c.status = 'lost')::int AS lost,
                       count(*) FILTER (WHERE c.status = 'void')::int AS void
                FROM social.calls c
                WHERE c.status <> 'open' AND c.author_id IN (SELECT author_id FROM calls)
                  AND EXISTS (SELECT 1 FROM football.fixtures f JOIN football.seasons s ON s.id = f.season_id WHERE f.id = c.fixture_id AND s.is_current)
                GROUP BY c.author_id
            )
            SELECT calls.pick, COALESCE(r.score, 0) AS score, COALESCE(r.won, 0) AS won, COALESCE(r.lost, 0) AS lost, COALESCE(r.void, 0) AS void
            FROM calls LEFT JOIN records r ON r.author_id = calls.author_id
            """, new { fixtureId }, r => (Pick: r.Get<string>("pick"), Record: new CallRecord(r.Get<int>("won"), r.Get<int>("lost"), r.Get<int>("void"), r.Get<decimal>("score"))), ct);
        decimal home = 0, draw = 0, away = 0;
        foreach (var (pick, record) in rows)
        {
            var weight = TierWeights.For(ReputationRules.TierFor(record, rules.Value));
            switch (pick)
            {
                case Outcomes.Home: home += weight; break;
                case Outcomes.Draw: draw += weight; break;
                case Outcomes.Away: away += weight; break;
            }
        }
        return new CallerTallyResult(rows.Count, home, draw, away);
    }
}
