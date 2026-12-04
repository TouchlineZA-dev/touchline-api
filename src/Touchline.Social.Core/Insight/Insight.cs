using System.Globalization;
using Touchline.Social.Core.Calls;
using Touchline.Social.Core.Reputation;

namespace Touchline.Social.Core.Insight;

/// <summary>The three outcomes of a match, as picks and Call parameters spell them.</summary>
public static class Outcomes
{
    public const string Home = "home";
    public const string Draw = "draw";
    public const string Away = "away";

    public static readonly IReadOnlyList<string> All = [Home, Draw, Away];

    public static bool IsValid(string? pick) => pick is Home or Draw or Away;
}

/// <summary>
/// How likely each outcome is according to one source, as shares that add up to 1. Fan picks, top predictors and the
/// stats estimate all produce shares; none of them are bookmaker odds.
/// </summary>
public sealed record Shares(decimal Home, decimal Draw, decimal Away)
{
    /// <summary>Shares from raw weights (counts, weighted counts, scores). Null when there's nothing to share out.</summary>
    public static Shares? FromWeights(decimal home, decimal draw, decimal away)
    {
        if (home < 0 || draw < 0 || away < 0) throw new ArgumentOutOfRangeException(nameof(home), "Weights can't be negative.");
        var total = home + draw + away;
        if (total <= 0) return null;
        return new Shares(Round(home / total), Round(draw / total), Round(away / total));
    }

    public decimal For(string outcome) => outcome switch
    {
        Outcomes.Home => Home,
        Outcomes.Draw => Draw,
        Outcomes.Away => Away,
        _ => throw new ArgumentException($"Unknown outcome '{outcome}'.", nameof(outcome)),
    };

    /// <summary>The outcome this source leans to; ties break home, then draw, then away.</summary>
    public string Leans => Home >= Draw && Home >= Away ? Outcomes.Home : Draw >= Away ? Outcomes.Draw : Outcomes.Away;

    /// <summary>"0.4500/0.2500/0.3000": the form stored in a signed pick_snapshot.</summary>
    public string Format() => string.Join('/', new[] { Home, Draw, Away }.Select(v => v.ToString("0.0000", CultureInfo.InvariantCulture)));

    public static Shares Parse(string text)
    {
        var parts = text.Split('/');
        if (parts.Length != 3) throw new FormatException($"'{text}' isn't home/draw/away shares.");
        var v = parts.Select(p => decimal.Parse(p, NumberStyles.Number, CultureInfo.InvariantCulture)).ToArray();
        return new Shares(v[0], v[1], v[2]);
    }

    private static decimal Round(decimal v) => Math.Round(v, 4, MidpointRounding.AwayFromZero);
}

/// <summary>
/// What a finished fixture counts as, judged the same way <see cref="CallResolver"/> judges a match_result Call:
/// only a full-time result (state 5) with both scores is a home win, draw or away win; extra time, penalties,
/// awarded and walk-over results and matches not played are void; anything else is still pending.
/// </summary>
public static class MatchOutcome
{
    public const string Void = "void";

    /// <summary>"home", "draw", "away", "void", or null while the result isn't known yet.</summary>
    public static string? Of(FixtureResult fixture, DateTimeOffset now, SocialRules rules)
    {
        var resolution = CallResolver.Resolve(CallTemplates.MatchResult, new Dictionary<string, string> { ["pick"] = Outcomes.Home }, fixture, now, rules);
        return resolution.Outcome switch
        {
            CallOutcome.Pending => null,
            CallOutcome.Void => Void,
            _ => fixture.HomeScore > fixture.AwayScore ? Outcomes.Home : fixture.HomeScore < fixture.AwayScore ? Outcomes.Away : Outcomes.Draw,
        };
    }

    /// <summary>W, D or L for <paramref name="teamId"/> in a decided fixture; null for void or pending ones.</summary>
    public static string? ResultFor(string? outcome, bool teamIsHome) => outcome switch
    {
        Outcomes.Draw => "D",
        Outcomes.Home => teamIsHome ? "W" : "L",
        Outcomes.Away => teamIsHome ? "L" : "W",
        _ => null,
    };
}

/// <summary>Fan picks for one fixture, and when their split may be shown.</summary>
public static class PickRules
{
    /// <summary>Below this many counted picks the split isn't shown ("not enough picks yet").</summary>
    public const int MinCountedPicks = 10;

    /// <summary>
    /// Whether the split may be shown: enough counted picks, and before kickoff only to fans who have picked themselves
    /// (so nobody copies the crowd). After kickoff everyone sees the frozen snapshot.
    /// </summary>
    public static bool ShowSplit(int countedTotal, bool locked, bool viewerHasPicked) =>
        countedTotal >= MinCountedPicks && (locked || viewerHasPicked);

    /// <summary>Whole-number percentages that add up to 100 (largest remainders get the rounding).</summary>
    public static (int Home, int Draw, int Away) Percentages(int home, int draw, int away)
    {
        var total = home + draw + away;
        if (total == 0) return (0, 0, 0);
        var raw = new[] { home * 100m / total, draw * 100m / total, away * 100m / total };
        var floors = raw.Select(v => (int)Math.Floor(v)).ToArray();
        var left = 100 - floors.Sum();
        foreach (var i in Enumerable.Range(0, 3).OrderByDescending(i => raw[i] - floors[i]).ThenBy(i => i).Take(left)) floors[i]++;
        return (floors[0], floors[1], floors[2]);
    }
}

/// <summary>How much a match_result Call counts towards "top predictors lean ...": by the caller's season tier.</summary>
public static class TierWeights
{
    public static int For(Tier tier) => tier switch
    {
        Tier.Rookie => 1,
        Tier.Starter => 2,
        Tier.Captain => 3,
        Tier.Oracle => 4,
        _ => 1,
    };
}

/// <summary>
/// A simple, explainable estimate from the football data only: recent form, head to head and home advantage. It is a
/// rule of thumb, not a trained model, and it's shown as one source among others, never as odds.
/// </summary>
public static class StatsEstimate
{
    /// <summary>The weight a home side gets for playing at home.</summary>
    public const decimal HomeAdvantage = 0.15m;

    /// <summary>A baseline every outcome starts with, so a short history can't make anything impossible.</summary>
    public const decimal Base = 1m;

    /// <param name="homeForm">The home team's last results, W/D/L.</param>
    /// <param name="awayForm">The away team's last results, W/D/L.</param>
    /// <param name="h2hHomeWins">Meetings the home team won (of the recent head to head).</param>
    /// <param name="h2hDraws">Meetings that were drawn.</param>
    /// <param name="h2hAwayWins">Meetings the away team won.</param>
    public static Shares Estimate(IReadOnlyList<string> homeForm, IReadOnlyList<string> awayForm, int h2hHomeWins, int h2hDraws, int h2hAwayWins)
    {
        var meetings = h2hHomeWins + h2hDraws + h2hAwayWins;
        decimal Share(int n) => meetings == 0 ? 0 : (decimal)n / meetings;
        var home = Base + PointsPerGame(homeForm) / 3m + Share(h2hHomeWins) + HomeAdvantage;
        var away = Base + PointsPerGame(awayForm) / 3m + Share(h2hAwayWins);
        // Draws get the baseline, plus whatever share of meetings were drawn, plus more when the sides are level.
        var draw = Base * 0.8m + Share(h2hDraws) + (1m - Math.Abs(PointsPerGame(homeForm) - PointsPerGame(awayForm)) / 3m) * 0.2m;
        return Shares.FromWeights(home, draw, away)!;
    }

    /// <summary>Points per game from W/D/L results (3, 1, 0); 1.5 with no results, so an unknown team is average.</summary>
    public static decimal PointsPerGame(IReadOnlyList<string> form) =>
        form.Count == 0 ? 1.5m : form.Sum(r => r switch { "W" => 3m, "D" => 1m, _ => 0m }) / form.Count;
}

/// <summary>One finished prediction: a source's shares and what happened.</summary>
public sealed record ScoredPrediction(Shares Shares, string Outcome);

public sealed record CalibrationBucket(decimal From, decimal To, int Count, decimal? MeanPredicted, decimal? ObservedRate);

public sealed record TrackRecord(int Matches, decimal? HitRate, decimal? Brier, IReadOnlyList<CalibrationBucket> Calibration);

/// <summary>How good a prediction source has been: hit rate, the 3-outcome Brier score, and calibration.</summary>
public static class Accuracy
{
    /// <summary>
    /// The 3-outcome Brier score: the sum over home, draw and away of (share - happened)², where happened is 1 for the
    /// real outcome and 0 otherwise. 0 is perfect, 2 is as wrong as possible; always guessing a third each scores 0.667.
    /// </summary>
    public static decimal Brier(Shares shares, string outcome) =>
        Outcomes.All.Sum(o => Square(shares.For(o) - (o == outcome ? 1m : 0m)));

    /// <summary>
    /// Track record over decided matches (void ones must be left out by the caller). Calibration groups every share
    /// (three per match) into ten buckets of 0.1 and compares the average share with how often that outcome happened.
    /// </summary>
    public static TrackRecord Score(IReadOnlyList<ScoredPrediction> predictions)
    {
        if (predictions.Count == 0) return new TrackRecord(0, null, null, Buckets([]));
        var hits = predictions.Count(p => p.Shares.Leans == p.Outcome);
        var brier = predictions.Average(p => Brier(p.Shares, p.Outcome));
        var points = predictions.SelectMany(p => Outcomes.All.Select(o => (Share: p.Shares.For(o), Happened: o == p.Outcome))).ToList();
        return new TrackRecord(predictions.Count, Round((decimal)hits / predictions.Count), Round(brier), Buckets(points));
    }

    private static List<CalibrationBucket> Buckets(IReadOnlyList<(decimal Share, bool Happened)> points)
    {
        var buckets = new List<CalibrationBucket>();
        for (var i = 0; i < 10; i++)
        {
            var from = i / 10m;
            var to = (i + 1) / 10m;
            var inBucket = points.Where(p => p.Share >= from && (i == 9 ? p.Share <= to : p.Share < to)).ToList();
            buckets.Add(new CalibrationBucket(from, to, inBucket.Count,
                inBucket.Count == 0 ? null : Round(inBucket.Average(p => p.Share)),
                inBucket.Count == 0 ? null : Round((decimal)inBucket.Count(p => p.Happened) / inBucket.Count)));
        }
        return buckets;
    }

    private static decimal Square(decimal v) => v * v;

    private static decimal Round(decimal v) => Math.Round(v, 4, MidpointRounding.AwayFromZero);
}
