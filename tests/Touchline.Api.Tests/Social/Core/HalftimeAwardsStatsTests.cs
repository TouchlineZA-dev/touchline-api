using Touchline.Social.Core.Insight;

namespace Touchline.Api.Tests.Social.Core;

/// <summary>The half-time switch maths, award tallies and windows, and the match stats panel, against hand-calculated numbers.</summary>
public sealed class HalftimeAwardsStatsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 16, 15, 0, TimeSpan.Zero);

    [Fact]
    public void The_halftime_window_opens_at_halftime_and_closes_at_the_second_half_or_the_time_cap()
    {
        Assert.True(HalftimeRules.IsOpen(3, T0, T0.AddMinutes(10), 25));
        Assert.False(HalftimeRules.IsOpen(3, T0, T0.AddMinutes(25), 25));     // the cap
        Assert.False(HalftimeRules.IsOpen(22, T0, T0.AddMinutes(10), 25));    // second half started
        Assert.False(HalftimeRules.IsOpen(3, null, T0, 25));                  // never seen at half-time
        Assert.False(HalftimeRules.IsOpen(2, T0, T0, 25));
        Assert.True(HalftimeRules.HasClosed(22, T0, T0.AddMinutes(1), 25));
        Assert.True(HalftimeRules.HasClosed(3, T0, T0.AddMinutes(25), 25));
        Assert.False(HalftimeRules.HasClosed(3, T0, T0.AddMinutes(24), 25));
        Assert.False(HalftimeRules.HasClosed(5, null, T0, 25));
        Assert.Equal(T0.AddMinutes(25), HalftimeRules.ClosesAt(T0, 25));
    }

    [Fact]
    public void Flows_move_counted_picks_and_add_up()
    {
        // Before 6 / 2 / 2. Two fans go home → draw, one away → home.
        var tally = HalftimeRules.Tally(new OutcomeCounts(6, 2, 2), [("home", "draw"), ("away", "home"), ("home", "draw")]);
        Assert.Equal(new OutcomeCounts(5, 4, 1), tally.After);
        Assert.Equal(10, tally.After.Total);
        Assert.Equal(3, tally.Switched);
        Assert.Equal(30, tally.SwitchedPct);
        Assert.Equal([new SwitchFlow("home", "draw", 2), new SwitchFlow("away", "home", 1)], tally.Flows);

        var none = HalftimeRules.Tally(new OutcomeCounts(0, 0, 0), []);
        Assert.Null(none.SwitchedPct);
        Assert.Empty(none.Flows);
        // 1 of 3 = 33.33 → 33; 2 of 3 = 66.67 → 67.
        Assert.Equal(33, HalftimeRules.Tally(new OutcomeCounts(3, 0, 0), [("home", "away")]).SwitchedPct);
        Assert.Equal(67, HalftimeRules.Tally(new OutcomeCounts(3, 0, 0), [("home", "away"), ("home", "draw")]).SwitchedPct);
    }

    [Fact]
    public void Switchers_and_stickers_are_scored_separately()
    {
        // Final picks after switching; result home. Switchers: draw, draw, home → 1 of 3 right (33%).
        // Stickers: home ×4, draw ×2, away ×1 → 4 of 7 right (57%).
        var fans = new List<(string, bool)>
        {
            ("draw", true), ("draw", true), ("home", true),
            ("home", false), ("home", false), ("home", false), ("home", false), ("draw", false), ("draw", false), ("away", false),
        };
        Assert.Equal((33, 57), HalftimeRules.Accuracy(fans, "home"));
        Assert.Equal((67, 29), HalftimeRules.Accuracy(fans, "draw"));
        Assert.Equal((null, null), HalftimeRules.Accuracy(fans, "void"));
        Assert.Equal((null, null), HalftimeRules.Accuracy(fans, null));
        Assert.Equal((null, 100), HalftimeRules.Accuracy([("home", false)], "home"));
    }

    [Fact]
    public void Award_ties_are_shared_and_percentages_add_up()
    {
        var tally = AwardRules.Tally(new Dictionary<long, int> { [11] = 3, [22] = 3, [33] = 1, [44] = 0 });
        Assert.Equal([11L, 22L], tally.Winners);
        Assert.Equal(7, tally.Counted);
        // 3/7 = 42.86, 3/7 = 42.86, 1/7 = 14.29 → floors 42, 42, 14 (98); the two .86 remainders get the rest.
        Assert.Equal([(11L, 3, 43), (22L, 3, 43), (33L, 1, 14)], tally.Top3.Select(s => (s.PlayerId, s.Votes, s.Pct)));
        Assert.DoesNotContain(tally.Standings, s => s.PlayerId == 44);

        var single = AwardRules.Tally(new Dictionary<long, int> { [5] = 2, [6] = 1, [7] = 1, [8] = 1 });
        Assert.Equal([5L], single.Winners);
        Assert.Equal(3, single.Top3.Count);
        Assert.Equal([6L, 7L], single.Top3.Skip(1).Select(s => s.PlayerId));   // ties ordered by player id

        Assert.Empty(AwardRules.Tally(new Dictionary<long, int>()).Winners);
        Assert.Equal([0, 0], AwardRules.Percentages([0, 0]));
        Assert.Equal([34, 33, 33], AwardRules.Percentages([1, 1, 1]));
    }

    [Fact]
    public void Award_windows_follow_the_settings()
    {
        Assert.Equal(T0.AddHours(24), AwardRules.MotmClosesAt(T0, 24));
        // Every result closed 30 hours after the last full time: opens then (before the 72-hour cap).
        Assert.Equal(T0.AddHours(30), AwardRules.MotwOpensAt(true, T0.AddHours(30), T0, 72));
        // Not every result closed: the cap.
        Assert.Equal(T0.AddHours(72), AwardRules.MotwOpensAt(false, T0.AddHours(30), T0, 72));
        // Results closed after the cap: the cap still wins.
        Assert.Equal(T0.AddHours(72), AwardRules.MotwOpensAt(true, T0.AddHours(80), T0, 72));
        Assert.Null(AwardRules.MotwOpensAt(true, T0, null, 72));
        Assert.Equal(T0.AddHours(48), AwardRules.MotwClosesAt(T0, 48));
    }

    [Theory]
    [InlineData(1, "0-15")]
    [InlineData(15, "0-15")]
    [InlineData(16, "16-30")]
    [InlineData(45, "31-45")]
    [InlineData(46, "46-60")]
    [InlineData(75, "61-75")]
    [InlineData(90, "76-90")]
    public void Goal_minutes_fall_in_15_minute_bands(int minute, string band) => Assert.Equal(band, MatchStats.BandOf(minute));

    /// <summary>
    /// The seeded example the database test uses for the home team:
    /// m1 2-1 (events: goals 10', 50', 80'; 1 card), m2 0-0 (events: 2 cards), m3 3-0 (no events), m6 1-1 (no events).
    /// </summary>
    [Fact]
    public void Team_stats_match_the_hand_calculation()
    {
        var stats = MatchStats.Compute([
            new StatsMatch(1, 2, 1, true, [10, 50, 80], 1),
            new StatsMatch(2, 0, 0, true, [], 2),
            new StatsMatch(3, 3, 0, false, [], 0),
            new StatsMatch(6, 1, 1, false, [], 0),
        ]);
        Assert.Equal(4, stats.Matches);
        Assert.Equal(new StatValue(1.5m, 4), stats.AvgGoalsFor);        // 6 / 4
        Assert.Equal(new StatValue(0.5m, 4), stats.AvgGoalsAgainst);    // 2 / 4
        Assert.Equal(new StatValue(50, 4), stats.BttsPct);              // m1, m6
        Assert.Equal(new StatValue(75, 4), stats.Over15Pct);            // m1, m3, m6
        Assert.Equal(new StatValue(50, 4), stats.Over25Pct);            // m1, m3
        Assert.Equal(new StatValue(0, 4), stats.Over35Pct);
        Assert.Equal(new StatValue(50, 4), stats.CleanSheetPct);        // m2, m3
        Assert.Equal(new StatValue(25, 4), stats.FailedToScorePct);     // m2
        // Events in m1 and m2 only: 3 goals, 1 in the first half; 3 cards over 2 matches.
        Assert.Equal(new StatValue(33, 2), stats.FirstHalfGoalsPct);
        Assert.Equal(2, stats.GoalsByBandSample);
        Assert.Equal([("0-15", 1, 33m), ("16-30", 0, 0m), ("31-45", 0, 0m), ("46-60", 1, 33m), ("61-75", 0, 0m), ("76-90", 1, 33m)],
            stats.GoalsByBand!.Select(b => (b.Band, b.Goals, b.Pct)));
        Assert.Equal(new StatValue(1.5m, 2), stats.AvgCards);
        Assert.Equal(2, stats.MatchesWithoutEvents);
        Assert.True(stats.EventsMissing);
    }

    [Fact]
    public void Without_events_the_event_metrics_are_omitted()
    {
        var stats = MatchStats.Compute([new StatsMatch(1, 1, 1, false, [], 0)]);
        Assert.Equal(new StatValue(100, 1), stats.BttsPct);
        Assert.Null(stats.FirstHalfGoalsPct);
        Assert.Null(stats.GoalsByBand);
        Assert.Null(stats.GoalsByBandSample);
        Assert.Null(stats.AvgCards);
        Assert.True(stats.EventsMissing);

        var empty = MatchStats.Compute([]);
        Assert.Equal(0, empty.Matches);
        Assert.Null(empty.AvgGoalsFor);
        Assert.Null(empty.BttsPct);
        Assert.False(empty.EventsMissing);
        Assert.Equal("Stats are for information only. Past results don't guarantee future results.", MatchStats.InfoLine);
    }
}
