using Touchline.Social.Core;
using Touchline.Social.Core.Calls;
using Touchline.Social.Core.Reputation;

namespace Touchline.Api.Tests.Social.Core;

public sealed class CallResolverTests
{
    private static readonly SocialRules Rules = new();
    private static readonly DateTimeOffset Kickoff = new(2026, 11, 28, 15, 30, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = Kickoff.AddHours(3);

    private static Dictionary<string, string> P(string raw) => raw.Split(',').Select(kv => kv.Split('=')).ToDictionary(kv => kv[0], kv => kv[1]);

    private static CallResolution Resolve(string template, string p, short? state, short? home, short? away, DateTimeOffset? now = null) =>
        CallResolver.Resolve(template, P(p), new FixtureResult(state, home, away, Kickoff), now ?? Later, Rules);

    [Theory]
    // match_result
    [InlineData("match_result", "pick=home", 2, 1, true)]
    [InlineData("match_result", "pick=home", 1, 1, false)]
    [InlineData("match_result", "pick=draw", 0, 0, true)]
    [InlineData("match_result", "pick=draw", 1, 1, true)]
    [InlineData("match_result", "pick=draw", 1, 0, false)]
    [InlineData("match_result", "pick=away", 0, 3, true)]
    [InlineData("match_result", "pick=away", 3, 0, false)]
    // btts
    [InlineData("btts", "pick=yes", 1, 1, true)]
    [InlineData("btts", "pick=yes", 0, 0, false)]
    [InlineData("btts", "pick=yes", 2, 0, false)]
    [InlineData("btts", "pick=no", 0, 0, true)]
    [InlineData("btts", "pick=no", 0, 1, true)]
    [InlineData("btts", "pick=no", 1, 1, false)]
    // total_goals: exactly 2 goals against 2.5, and the edges of every line
    [InlineData("total_goals", "line=2.5,pick=under", 1, 1, true)]
    [InlineData("total_goals", "line=2.5,pick=over", 1, 1, false)]
    [InlineData("total_goals", "line=2.5,pick=over", 2, 1, true)]
    [InlineData("total_goals", "line=0.5,pick=over", 0, 0, false)]
    [InlineData("total_goals", "line=0.5,pick=under", 0, 0, true)]
    [InlineData("total_goals", "line=0.5,pick=over", 0, 1, true)]
    [InlineData("total_goals", "line=5.5,pick=over", 3, 3, true)]
    [InlineData("total_goals", "line=5.5,pick=under", 3, 2, true)]
    // clean_sheet
    [InlineData("clean_sheet", "team=home,pick=yes", 0, 0, true)]
    [InlineData("clean_sheet", "team=home,pick=yes", 3, 0, true)]
    [InlineData("clean_sheet", "team=home,pick=yes", 3, 1, false)]
    [InlineData("clean_sheet", "team=away,pick=yes", 1, 0, false)]
    [InlineData("clean_sheet", "team=away,pick=no", 1, 0, true)]
    [InlineData("clean_sheet", "team=away,pick=yes", 0, 2, true)]
    public void Full_time_results_decide_every_template(string template, string p, short home, short away, bool won)
    {
        var r = Resolve(template, p, 5, home, away);
        Assert.Equal(won ? CallOutcome.Won : CallOutcome.Lost, r.Outcome);
        Assert.Equal($"final_score {home}-{away}", r.Detail);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public void Extra_time_and_penalties_void_the_call(short state)
    {
        var r = Resolve("match_result", "pick=home", state, 2, 1);
        Assert.Equal((CallOutcome.Void, CallResolver.ExtraTime), (r.Outcome, r.Detail));
    }

    [Theory]
    [InlineData(14)]
    [InlineData(17)]
    public void Awarded_and_walk_over_void_the_call(short state) =>
        Assert.Equal((CallOutcome.Void, CallResolver.Awarded), (Resolve("btts", "pick=no", state, 3, 0).Outcome, Resolve("btts", "pick=no", state, 3, 0).Detail));

    [Theory]
    [InlineData(10)]
    [InlineData(12)]
    [InlineData(15)]
    [InlineData(20)]
    public void Matches_not_played_void_the_call(short state)
    {
        var r = Resolve("match_result", "pick=draw", state, null, null);
        Assert.Equal((CallOutcome.Void, CallResolver.NotPlayed), (r.Outcome, r.Detail));
    }

    [Theory]
    [InlineData((short)1)]
    [InlineData((short)2)]
    [InlineData((short)3)]
    [InlineData((short)11)]   // suspended: may resume
    [InlineData((short)19)]
    [InlineData((short)22)]
    [InlineData((short)99)]   // unknown state
    public void Anything_else_waits(short state) => Assert.Equal(CallOutcome.Pending, Resolve("match_result", "pick=home", state, 1, 0).Outcome);

    [Fact]
    public void Full_time_without_both_scores_waits()
    {
        Assert.Equal(CallOutcome.Pending, Resolve("match_result", "pick=home", 5, 1, null).Outcome);
        Assert.Equal(CallOutcome.Pending, Resolve("match_result", "pick=home", null, null, null).Outcome);
    }

    [Fact]
    public void Waiting_calls_are_voided_after_the_maximum_wait()
    {
        Assert.Equal(CallOutcome.Pending, Resolve("btts", "pick=yes", 19, null, null, Kickoff.AddDays(7)).Outcome);
        var r = Resolve("btts", "pick=yes", 19, null, null, Kickoff.AddDays(7).AddSeconds(1));
        Assert.Equal((CallOutcome.Void, CallResolver.NoResult), (r.Outcome, r.Detail));
    }
}

public sealed class CallScoreTests
{
    private static readonly SocialRules Rules = new();

    [Fact]
    public void Worked_example_from_the_plan()
    {
        // 80% confident, 70% of voters disagreed.
        Assert.Equal(13.60m, CallScore.Points(CallOutcome.Won, 80, 0.70m, Rules));
        Assert.Equal(-8.00m, CallScore.Points(CallOutcome.Lost, 80, 0.70m, Rules));
        // A safe Call only 10% disagreed with, right.
        Assert.Equal(8.80m, CallScore.Points(CallOutcome.Won, 80, 0.10m, Rules));
    }

    [Fact]
    public void Void_scores_nothing_and_extremes_work()
    {
        Assert.Equal(0m, CallScore.Points(CallOutcome.Void, 100, 1m, Rules));
        Assert.Equal(20.00m, CallScore.Points(CallOutcome.Won, 100, 1m, Rules));
        Assert.Equal(5.00m, CallScore.Points(CallOutcome.Won, 50, 0m, Rules));
        Assert.Equal(-10.00m, CallScore.Points(CallOutcome.Lost, 100, 0m, Rules));
        Assert.Equal(-5.00m, CallScore.Points(CallOutcome.Lost, 50, 0.9m, Rules));
    }

    [Fact]
    public void Points_are_rounded_to_two_places()
    {
        // 2 of 3 disagreed: share 0.6667; 10 × 1.6667 × 0.80 = 13.3336 → 13.33.
        var share = CallScore.DisagreeShare(1, 2);
        Assert.Equal(0.6667m, share);
        Assert.Equal(13.33m, CallScore.Points(CallOutcome.Won, 80, share, Rules));
        // 10 × 1.1235 × 0.67 = 7.52745 → 7.53 (half away from zero).
        Assert.Equal(7.53m, CallScore.Points(CallOutcome.Won, 67, 0.1235m, Rules));
        Assert.Equal(-6.70m, CallScore.Points(CallOutcome.Lost, 67, 0.5m, Rules));
    }

    [Fact]
    public void Disagree_share()
    {
        Assert.Equal(0m, CallScore.DisagreeShare(0, 0));
        Assert.Equal(0.7m, CallScore.DisagreeShare(3, 7));
        Assert.Equal(1m, CallScore.DisagreeShare(0, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => CallScore.DisagreeShare(-1, 2));
    }

    [Fact]
    public void Out_of_range_inputs_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CallScore.Points(CallOutcome.Won, 49, 0.5m, Rules));
        Assert.Throws<ArgumentOutOfRangeException>(() => CallScore.Points(CallOutcome.Won, 101, 0.5m, Rules));
        Assert.Throws<ArgumentOutOfRangeException>(() => CallScore.Points(CallOutcome.Won, 80, 1.01m, Rules));
    }
}

public sealed class ReputationTests
{
    private static readonly SocialRules Rules = new();

    [Theory]
    [InlineData(9, 0, 500, Tier.Rookie)]      // under 10 decided: Rookie whatever the score
    [InlineData(5, 4, 0, Tier.Rookie)]
    [InlineData(6, 4, 49.99, Tier.Starter)]
    [InlineData(6, 4, -20, Tier.Starter)]
    [InlineData(6, 4, 50, Tier.Captain)]
    [InlineData(6, 4, 149.99, Tier.Captain)]
    [InlineData(6, 4, 150, Tier.Oracle)]
    public void Tiers(int won, int lost, double score, Tier expected) =>
        Assert.Equal(expected, ReputationRules.TierFor(new CallRecord(won, lost, 3, (decimal)score), Rules));

    [Fact]
    public void Void_calls_dont_count_towards_the_ten()
    {
        Assert.Equal(Tier.Rookie, ReputationRules.TierFor(new CallRecord(5, 4, 20, 200m), Rules));
        Assert.Null(ReputationRules.Accuracy(new CallRecord(5, 4, 20, 0m), Rules));
    }

    [Fact]
    public void Accuracy_appears_after_ten_decided()
    {
        Assert.Null(ReputationRules.Accuracy(new CallRecord(9, 0, 0, 0m), Rules));
        Assert.Equal(0.7m, ReputationRules.Accuracy(new CallRecord(7, 3, 0, 0m), Rules));
        Assert.Equal(0.6667m, ReputationRules.Accuracy(new CallRecord(8, 4, 1, 0m), Rules));
    }
}
