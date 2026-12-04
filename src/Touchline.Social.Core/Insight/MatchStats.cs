namespace Touchline.Social.Core.Insight;

/// <summary>
/// One finished match from a team's side: its goals, the opponent's, and (when the match has events) the minute of every
/// goal in it and the team's cards. Minutes in added time keep their base minute (45+2 is 45, 90+3 is 90).
/// </summary>
public sealed record StatsMatch(int FixtureId, int GoalsFor, int GoalsAgainst, bool HasEvents, IReadOnlyList<int> GoalMinutes, int Cards);

/// <summary>A metric and how many matches it's based on.</summary>
public sealed record StatValue(decimal Value, int Sample);

/// <summary>Goals in one 15-minute band across the sample (all goals in those matches, both teams).</summary>
public sealed record GoalBand(string Band, int Goals, decimal Pct);

/// <summary>
/// Football stats over a sample of finished matches. Every metric carries its sample size. The event-based ones
/// (first-half goals, goals by band, cards) use only matches that have events; with none they're null and
/// <see cref="EventsMissing"/> says why.
/// </summary>
public sealed record TeamStats(int Matches, StatValue? AvgGoalsFor, StatValue? AvgGoalsAgainst, StatValue? BttsPct, StatValue? Over15Pct,
    StatValue? Over25Pct, StatValue? Over35Pct, StatValue? CleanSheetPct, StatValue? FailedToScorePct, StatValue? FirstHalfGoalsPct,
    IReadOnlyList<GoalBand>? GoalsByBand, int? GoalsByBandSample, StatValue? AvgCards, int MatchesWithoutEvents)
{
    /// <summary>True when some matches in the sample have no events, so the event-based metrics use fewer matches (or none).</summary>
    public bool EventsMissing => MatchesWithoutEvents > 0;
}

/// <summary>The match stats panel's maths (023): plain counts and averages, nothing predictive.</summary>
public static class MatchStats
{
    public const int DefaultLast = 10;
    public const int MaxLast = 20;

    /// <summary>The line every stats area shows.</summary>
    public const string InfoLine = "Stats are for information only. Past results don't guarantee future results.";

    public static readonly IReadOnlyList<string> Bands = ["0-15", "16-30", "31-45", "46-60", "61-75", "76-90"];

    public static string BandOf(int minute) => minute switch
    {
        <= 15 => "0-15",
        <= 30 => "16-30",
        <= 45 => "31-45",
        <= 60 => "46-60",
        <= 75 => "61-75",
        _ => "76-90",
    };

    public static TeamStats Compute(IReadOnlyList<StatsMatch> matches)
    {
        var n = matches.Count;
        StatValue? Avg(Func<StatsMatch, int> f) => n == 0 ? null : new StatValue(Math.Round((decimal)matches.Sum(f) / n, 2, MidpointRounding.AwayFromZero), n);
        StatValue? Pct(Func<StatsMatch, bool> f) => n == 0 ? null : new StatValue(Percent(matches.Count(f), n), n);

        var withEvents = matches.Where(m => m.HasEvents).ToList();
        var e = withEvents.Count;
        var minutes = withEvents.SelectMany(m => m.GoalMinutes).ToList();
        StatValue? firstHalf = null;
        IReadOnlyList<GoalBand>? bands = null;
        StatValue? cards = null;
        if (e > 0)
        {
            firstHalf = new StatValue(minutes.Count == 0 ? 0 : Percent(minutes.Count(m => m <= 45), minutes.Count), e);
            bands = Bands.Select(b =>
            {
                var goals = minutes.Count(m => BandOf(m) == b);
                return new GoalBand(b, goals, minutes.Count == 0 ? 0 : Percent(goals, minutes.Count));
            }).ToList();
            cards = new StatValue(Math.Round((decimal)withEvents.Sum(m => m.Cards) / e, 2, MidpointRounding.AwayFromZero), e);
        }

        return new TeamStats(n,
            Avg(m => m.GoalsFor), Avg(m => m.GoalsAgainst),
            Pct(m => m.GoalsFor > 0 && m.GoalsAgainst > 0),
            Pct(m => m.GoalsFor + m.GoalsAgainst > 1), Pct(m => m.GoalsFor + m.GoalsAgainst > 2), Pct(m => m.GoalsFor + m.GoalsAgainst > 3),
            Pct(m => m.GoalsAgainst == 0), Pct(m => m.GoalsFor == 0),
            firstHalf, bands, e > 0 ? e : null, cards, n - e);
    }

    /// <summary>A whole-number percentage, half away from zero.</summary>
    public static decimal Percent(int part, int whole) => whole == 0 ? 0 : Math.Round(part * 100m / whole, 0, MidpointRounding.AwayFromZero);
}
