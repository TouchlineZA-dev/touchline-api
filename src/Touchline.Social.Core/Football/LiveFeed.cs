namespace Touchline.Social.Core.Football;

/// <summary>A row of football.match_events (written by touchline-sync) with the names already looked up.</summary>
public sealed record MatchEventFacts(
    int EventId,
    int FixtureId,
    short TypeId,
    int? TeamId,
    string? TeamName,
    string? PlayerName,
    string? RelatedPlayerName,
    short? Minute,
    short? ExtraMinute,
    string? Addition,
    bool Rescinded);

/// <summary>
/// One line in a live room's match feed. SourceKey is unique per happening, so it is announced once even if
/// the pump sees it again or several API instances run.
/// </summary>
public sealed record FeedItem(string SourceKey, string Kind, short? Minute, short? ExtraMinute, int? TeamId, string Text);

/// <summary>Turns match events and state changes into short feed lines fans react to.</summary>
public static class LiveFeed
{
    public static FeedItem? FromEvent(MatchEventFacts e)
    {
        var who = Name(e.PlayerName, e.TeamName);
        var team = e.TeamName ?? "their team";
        var at = MinuteText(e.Minute, e.ExtraMinute);
        (string Kind, string Text)? line = e.TypeId switch
        {
            EventTypes.Goal => ("goal", $"GOAL! {who} scores for {team}{at}"),
            EventTypes.OwnGoal => ("own_goal", $"Own goal by {who} ({team}){at}"),
            EventTypes.PenaltyScored => ("penalty_goal", $"Penalty scored by {who} for {team}{at}"),
            EventTypes.PenaltyMissed => ("penalty_missed", $"Penalty missed by {who} ({team}){at}"),
            EventTypes.YellowCard => ("yellow_card", $"Yellow card: {who} ({team}){at}"),
            EventTypes.RedCard => ("red_card", $"RED CARD: {who} ({team}) is sent off{at}"),
            EventTypes.SecondYellowRed => ("second_yellow", $"Second yellow: {who} ({team}) is sent off{at}"),
            EventTypes.Substitution => ("substitution",
                $"Substitution ({team}): {e.PlayerName ?? "unknown"} and {e.RelatedPlayerName ?? "unknown"}{at}"),
            EventTypes.Var => ("var", $"VAR check{(string.IsNullOrWhiteSpace(e.Addition) ? "" : ": " + e.Addition.Trim())}{at}"),
            _ => null,
        };
        return line is null ? null : new FeedItem($"event:{e.EventId}", line.Value.Kind, e.Minute, e.ExtraMinute, e.TeamId, line.Value.Text);
    }

    /// <summary>A follow-up line when the provider marks an event as rescinded (e.g. a goal ruled out by VAR).</summary>
    public static FeedItem? Rescinded(MatchEventFacts e)
    {
        if (!e.Rescinded) return null;
        var original = FromEvent(e with { Rescinded = false });
        if (original is null) return null;
        return new FeedItem($"event:{e.EventId}:rescinded", "rescinded", e.Minute, e.ExtraMinute, e.TeamId,
            $"Overturned: {original.Text}");
    }

    /// <summary>A line for the moments fans talk about: kickoff, half-time, full time, a postponement.</summary>
    public static FeedItem? FromState(int fixtureId, short? stateId, string homeTeam, string awayTeam, short? homeScore, short? awayScore)
    {
        var score = homeScore is not null && awayScore is not null ? $"{homeTeam} {homeScore}-{awayScore} {awayTeam}" : $"{homeTeam} v {awayTeam}";
        (string Phase, string Text)? line = stateId switch
        {
            MatchStates.FirstHalf => ("kickoff", $"Kick-off: {homeTeam} v {awayTeam}"),
            MatchStates.HalfTime => ("half_time", $"Half-time: {score}"),
            MatchStates.SecondHalf => ("second_half", $"Second half under way: {score}"),
            6 => ("extra_time", $"Extra time: {score}"),
            9 => ("penalties", $"Penalties: {score}"),
            MatchStates.FullTime or MatchStates.AfterExtraTime or MatchStates.AfterPenalties => ("full_time", $"Full time: {score}"),
            10 => ("postponed", $"Postponed: {homeTeam} v {awayTeam}"),
            11 => ("suspended", $"Suspended: {score}"),
            12 => ("cancelled", $"Cancelled: {homeTeam} v {awayTeam}"),
            15 => ("abandoned", $"Abandoned: {score}"),
            18 => ("interrupted", $"Play interrupted: {score}"),
            _ => null,
        };
        return line is null ? null : new FeedItem($"state:{fixtureId}:{line.Value.Phase}", line.Value.Phase, null, null, null, line.Value.Text);
    }

    public static string MinuteText(short? minute, short? extra) =>
        minute is null ? "" : extra is > 0 ? $" ({minute}+{extra}')" : $" ({minute}')";

    private static string Name(string? player, string? team) =>
        string.IsNullOrWhiteSpace(player) ? $"a {team ?? "team"} player" : player.Trim();
}
