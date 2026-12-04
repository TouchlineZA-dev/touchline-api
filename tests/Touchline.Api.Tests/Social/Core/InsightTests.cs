using Touchline.Social.Core;
using Touchline.Social.Core.Calls;
using Touchline.Social.Core.Insight;
using Touchline.Social.Core.Reputation;

namespace Touchline.Api.Tests.Social.Core;

/// <summary>Match Insight's pure rules: shares, pick thresholds, tier weights, the stats estimate and accuracy maths.</summary>
public sealed class InsightTests
{
    private static readonly SocialRules Rules = new();
    private static readonly DateTimeOffset Kickoff = new(2026, 11, 28, 15, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Shares_come_from_weights_and_round_trip_through_the_signed_form()
    {
        var s = Shares.FromWeights(2, 1, 1)!;
        Assert.Equal(new Shares(0.5m, 0.25m, 0.25m), s);
        Assert.Equal("0.5000/0.2500/0.2500", s.Format());
        Assert.Equal(s, Shares.Parse(s.Format()));
        Assert.Null(Shares.FromWeights(0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Shares.FromWeights(-1, 1, 1));
        Assert.Throws<FormatException>(() => Shares.Parse("0.5/0.5"));
    }

    [Theory]
    [InlineData(0.5, 0.3, 0.2, "home")]
    [InlineData(0.2, 0.5, 0.3, "draw")]
    [InlineData(0.2, 0.3, 0.5, "away")]
    [InlineData(0.4, 0.4, 0.2, "home")]   // ties break home, then draw
    [InlineData(0.2, 0.4, 0.4, "draw")]
    public void Leans_to_the_biggest_share(double h, double d, double a, string expected) =>
        Assert.Equal(expected, new Shares((decimal)h, (decimal)d, (decimal)a).Leans);

    [Theory]
    [InlineData(1, 1, 1, 34, 33, 33)]
    [InlineData(2, 1, 0, 67, 33, 0)]
    [InlineData(5, 3, 2, 50, 30, 20)]
    [InlineData(0, 0, 0, 0, 0, 0)]
    [InlineData(1, 1, 4, 17, 17, 66)]
    public void Percentages_add_up_to_100_by_largest_remainder(int h, int d, int a, int eh, int ed, int ea)
    {
        var p = PickRules.Percentages(h, d, a);
        Assert.Equal((eh, ed, ea), p);
        if (h + d + a > 0) Assert.Equal(100, p.Home + p.Draw + p.Away);
    }

    [Theory]
    [InlineData(9, false, true, false)]    // not enough picks
    [InlineData(9, true, true, false)]
    [InlineData(10, false, false, false)]  // before kickoff only fans who picked see it
    [InlineData(10, false, true, true)]
    [InlineData(10, true, false, true)]    // after kickoff everyone sees the snapshot
    public void The_split_shows_only_with_ten_counted_picks_and_before_kickoff_only_to_pickers(int counted, bool locked, bool picked, bool shown) =>
        Assert.Equal(shown, PickRules.ShowSplit(counted, locked, picked));

    [Fact]
    public void Tier_weights_are_1_to_4()
    {
        Assert.Equal(1, TierWeights.For(Tier.Rookie));
        Assert.Equal(2, TierWeights.For(Tier.Starter));
        Assert.Equal(3, TierWeights.For(Tier.Captain));
        Assert.Equal(4, TierWeights.For(Tier.Oracle));
    }

    [Theory]
    [InlineData((short)5, (short)2, (short)1, "home")]
    [InlineData((short)5, (short)0, (short)0, "draw")]
    [InlineData((short)5, (short)1, (short)3, "away")]
    [InlineData((short)7, (short)2, (short)1, "void")]   // after extra time
    [InlineData((short)8, (short)1, (short)1, "void")]   // penalties
    [InlineData((short)14, (short)3, (short)0, "void")]  // awarded
    [InlineData((short)17, (short)3, (short)0, "void")]  // walk-over
    public void Match_outcome_follows_the_Call_resolver(short state, short home, short away, string expected) =>
        Assert.Equal(expected, MatchOutcome.Of(new FixtureResult(state, home, away, Kickoff), Kickoff.AddHours(3), Rules));

    [Fact]
    public void Match_outcome_is_pending_before_full_time()
    {
        Assert.Null(MatchOutcome.Of(new FixtureResult(1, null, null, Kickoff), Kickoff.AddHours(-1), Rules));
        Assert.Null(MatchOutcome.Of(new FixtureResult(3, 1, 0, Kickoff), Kickoff.AddMinutes(40), Rules));
    }

    [Fact]
    public void Results_read_from_either_side()
    {
        Assert.Equal("W", MatchOutcome.ResultFor("home", teamIsHome: true));
        Assert.Equal("L", MatchOutcome.ResultFor("home", teamIsHome: false));
        Assert.Equal("W", MatchOutcome.ResultFor("away", teamIsHome: false));
        Assert.Equal("D", MatchOutcome.ResultFor("draw", teamIsHome: false));
        Assert.Null(MatchOutcome.ResultFor("void", teamIsHome: true));
        Assert.Null(MatchOutcome.ResultFor(null, teamIsHome: true));
    }

    [Fact]
    public void Stats_estimate_with_no_history_is_home_advantage_only()
    {
        // home = 1 + 1.5/3 + 0 + 0.15 = 1.65; away = 1 + 0.5 = 1.5; draw = 0.8 + 0 + 0.2 = 1.0; total 4.15
        var s = StatsEstimate.Estimate([], [], 0, 0, 0);
        Assert.Equal(new Shares(0.3976m, 0.2410m, 0.3614m), s);
    }

    [Fact]
    public void Stats_estimate_uses_form_and_head_to_head()
    {
        // home form WWWWW (3 ppg), away LLLLL (0 ppg), h2h 2-1-2:
        // home = 1 + 1 + 0.4 + 0.15 = 2.55; away = 1 + 0 + 0.4 = 1.4; draw = 0.8 + 0.2 + 0 = 1.0; total 4.95
        var s = StatsEstimate.Estimate(["W", "W", "W", "W", "W"], ["L", "L", "L", "L", "L"], 2, 1, 2);
        Assert.Equal(new Shares(0.5152m, 0.2020m, 0.2828m), s);
        Assert.Equal(1.5m, StatsEstimate.PointsPerGame([]));
        Assert.Equal(1m, StatsEstimate.PointsPerGame(["W", "L", "L"]));
    }

    [Fact]
    public void Brier_matches_hand_calculation()
    {
        // (0.5-1)² + 0.3² + 0.2² = 0.25 + 0.09 + 0.04
        Assert.Equal(0.38m, Accuracy.Brier(new Shares(0.5m, 0.3m, 0.2m), "home"));
        // 0.2² + 0.3² + (0.5-1)²... for home: (0.2-1)² + 0.3² + 0.5² = 0.64 + 0.09 + 0.25
        Assert.Equal(0.98m, Accuracy.Brier(new Shares(0.2m, 0.3m, 0.5m), "home"));
        Assert.Equal(0m, Accuracy.Brier(new Shares(0m, 1m, 0m), "draw"));
        Assert.Equal(2m, Accuracy.Brier(new Shares(1m, 0m, 0m), "away"));
        // A flat third each scores two thirds.
        Assert.Equal(0.6667m, Math.Round(Accuracy.Brier(new Shares(0.3333m, 0.3333m, 0.3334m), "home"), 4));
    }

    [Fact]
    public void Track_record_hit_rate_brier_and_calibration_match_hand_calculation()
    {
        var record = Accuracy.Score([
            new ScoredPrediction(new Shares(0.5m, 0.3m, 0.2m), "home"),   // leaned home: hit, Brier 0.38
            new ScoredPrediction(new Shares(0.2m, 0.3m, 0.5m), "home"),   // leaned away: miss, Brier 0.98
        ]);
        Assert.Equal(2, record.Matches);
        Assert.Equal(0.5m, record.HitRate);
        Assert.Equal(0.68m, record.Brier);
        Assert.Equal(10, record.Calibration.Count);

        // Shares 0.5 (happened), 0.3, 0.2 and 0.2 (happened), 0.3, 0.5.
        var b2 = record.Calibration[2];
        Assert.Equal((0.2m, 0.3m, 2, 0.2m, 0.5m), (b2.From, b2.To, b2.Count, b2.MeanPredicted, b2.ObservedRate));
        var b3 = record.Calibration[3];
        Assert.Equal((2, 0.3m, 0m), (b3.Count, b3.MeanPredicted, b3.ObservedRate));
        var b5 = record.Calibration[5];
        Assert.Equal((2, 0.5m, 0.5m), (b5.Count, b5.MeanPredicted, b5.ObservedRate));
        Assert.All(record.Calibration.Where((_, i) => i is not (2 or 3 or 5)), b => { Assert.Equal(0, b.Count); Assert.Null(b.ObservedRate); });
    }

    [Fact]
    public void A_share_of_one_lands_in_the_last_bucket()
    {
        var record = Accuracy.Score([new ScoredPrediction(new Shares(1m, 0m, 0m), "home")]);
        Assert.Equal(1, record.Calibration[9].Count);
        Assert.Equal(1m, record.Calibration[9].ObservedRate);
        Assert.Equal(2, record.Calibration[0].Count);
    }

    [Fact]
    public void An_empty_track_record_has_no_rates()
    {
        var record = Accuracy.Score([]);
        Assert.Equal(0, record.Matches);
        Assert.Null(record.HitRate);
        Assert.Null(record.Brier);
        Assert.Equal(10, record.Calibration.Count);
    }
}
