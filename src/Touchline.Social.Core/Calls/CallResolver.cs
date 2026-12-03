using System.Globalization;
using Touchline.Social.Core.Football;

namespace Touchline.Social.Core.Calls;

public enum CallOutcome
{
    /// <summary>Not decided yet: the match hasn't finished, or its result isn't in the database yet.</summary>
    Pending,
    Won,
    Lost,
    Void,
}

/// <summary>What the database says about a fixture when a Call is checked.</summary>
public sealed record FixtureResult(short? StateId, short? HomeScore, short? AwayScore, DateTimeOffset? Kickoff);

/// <param name="Detail">Why, in a few words: the final score, or the reason a Call was voided.</param>
public sealed record CallResolution(CallOutcome Outcome, string Detail);

/// <summary>
/// Decides a Call from the fixture's state and score. Rules (docs/PLAN.md, "Calls"):
/// - Judged only on a match that ended at full time (state 5, FT) with both scores present.
/// - Extra time or penalties (states 7 and 8) void the Call: the stored score includes extra time and the
///   90-minute score isn't kept separately, so the Call can't be judged fairly.
/// - Awarded or walk-over results (14, 17) void it: no match was played.
/// - Postponed, cancelled, abandoned or deleted (10, 12, 15, 20) void it.
/// - Anything else waits, until <see cref="SocialRules.CallMaxWaitDays"/> after kickoff, then voids.
/// </summary>
public static class CallResolver
{
    public const string ExtraTime = "went_to_extra_time";
    public const string NotPlayed = "not_played";
    public const string Awarded = "result_awarded";
    public const string NoResult = "no_result_in_time";

    public static CallResolution Resolve(string templateId, IReadOnlyDictionary<string, string> p, FixtureResult fixture,
        DateTimeOffset now, SocialRules rules)
    {
        var state = MatchStates.For(fixture.StateId);
        switch (fixture.StateId)
        {
            case MatchStates.FullTime when fixture.HomeScore is { } home && fixture.AwayScore is { } away:
                var won = Decide(templateId, p, home, away);
                return new CallResolution(won ? CallOutcome.Won : CallOutcome.Lost, $"final_score {home}-{away}");
            case MatchStates.AfterExtraTime or MatchStates.AfterPenalties:
                return new CallResolution(CallOutcome.Void, ExtraTime);
            case 14 or 17:
                return new CallResolution(CallOutcome.Void, Awarded);
        }
        if (state.Status == MatchStatus.NoResult && state.Settled)
        {
            return new CallResolution(CallOutcome.Void, NotPlayed);
        }
        if (fixture.Kickoff is { } kickoff && now - kickoff > TimeSpan.FromDays(rules.CallMaxWaitDays))
        {
            return new CallResolution(CallOutcome.Void, NoResult);
        }
        return new CallResolution(CallOutcome.Pending, "waiting_for_result");
    }

    /// <summary>True when the Call's pick matches the final score.</summary>
    public static bool Decide(string templateId, IReadOnlyDictionary<string, string> p, int home, int away)
    {
        switch (templateId)
        {
            case CallTemplates.MatchResult:
                var result = home > away ? "home" : home < away ? "away" : "draw";
                return p["pick"] == result;
            case CallTemplates.BothTeamsScore:
                return (home > 0 && away > 0) == (p["pick"] == "yes");
            case CallTemplates.TotalGoals:
                var line = decimal.Parse(p["line"], CultureInfo.InvariantCulture);
                var over = home + away > line;
                return over == (p["pick"] == "over");
            case CallTemplates.CleanSheet:
                var conceded = p["team"] == "home" ? away : home;
                return (conceded == 0) == (p["pick"] == "yes");
            default:
                throw new ArgumentException($"Unknown Call template '{templateId}'.", nameof(templateId));
        }
    }
}
