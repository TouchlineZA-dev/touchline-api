namespace Touchline.Social.Core.Football;

public enum MatchStatus
{
    Scheduled,
    Live,
    Finished,
    NoResult,
    Unknown,
}

/// <summary>How one Sportmonks fixture state is read.</summary>
/// <param name="Played">The match was (or is being) played on the pitch.</param>
/// <param name="ResultFinal">The scoreline is final.</param>
/// <param name="Settled">Nothing more will happen: final, awarded, or won't be played.</param>
public sealed record MatchState(short? StateId, string Code, MatchStatus Status, bool Played, bool ResultFinal, bool Settled);

/// <summary>
/// The Sportmonks fixture states, copied from touchline-api's Business/MatchStatus.cs (team decision
/// 2026-11-23) so both services read a state the same way. If touchline-api's matrix changes, change this too.
/// </summary>
public static class MatchStates
{
    public const short NotStarted = 1;
    public const short FirstHalf = 2;
    public const short HalfTime = 3;
    public const short FullTime = 5;
    public const short AfterExtraTime = 7;
    public const short AfterPenalties = 8;
    public const short SecondHalf = 22;

    private static readonly IReadOnlyDictionary<short, MatchState> Known = new Dictionary<short, MatchState>
    {
        [1] = new(1, "NS", MatchStatus.Scheduled, false, false, false),
        [2] = new(2, "INPLAY_1ST_HALF", MatchStatus.Live, true, false, false),
        [3] = new(3, "HT", MatchStatus.Live, true, false, false),
        [4] = new(4, "BREAK", MatchStatus.Live, true, false, false),
        [5] = new(5, "FT", MatchStatus.Finished, true, true, true),
        [6] = new(6, "INPLAY_ET", MatchStatus.Live, true, false, false),
        [7] = new(7, "AET", MatchStatus.Finished, true, true, true),
        [8] = new(8, "FT_PEN", MatchStatus.Finished, true, true, true),
        [9] = new(9, "INPLAY_PENALTIES", MatchStatus.Live, true, false, false),
        [10] = new(10, "POSTPONED", MatchStatus.NoResult, false, false, true),
        [11] = new(11, "SUSPENDED", MatchStatus.NoResult, false, false, false),
        [12] = new(12, "CANCELLED", MatchStatus.NoResult, false, false, true),
        [13] = new(13, "TBA", MatchStatus.Scheduled, false, false, false),
        [14] = new(14, "WO", MatchStatus.Finished, false, true, true),
        [15] = new(15, "ABANDONED", MatchStatus.NoResult, false, false, true),
        [16] = new(16, "DELAYED", MatchStatus.Scheduled, false, false, false),
        [17] = new(17, "AWARDED", MatchStatus.Finished, false, true, true),
        [18] = new(18, "INTERRUPTED", MatchStatus.Live, true, false, false),
        [19] = new(19, "AWAITING_UPDATES", MatchStatus.Scheduled, false, false, false),
        [20] = new(20, "DELETED", MatchStatus.NoResult, false, false, true),
        [21] = new(21, "EXTRA_TIME_BREAK", MatchStatus.Live, true, false, false),
        [22] = new(22, "INPLAY_2ND_HALF", MatchStatus.Live, true, false, false),
        [23] = new(23, "INPLAY_ET_2ND_HALF", MatchStatus.Live, true, false, false),
        [25] = new(25, "PEN_BREAK", MatchStatus.Live, true, false, false),
        [26] = new(26, "PENDING", MatchStatus.Scheduled, false, false, false),
    };

    /// <summary>
    /// States in which a fixture hasn't started: not started (1), to be announced (13), delayed (16), or no state yet.
    /// Calls and votes are only taken in these (migration 003, social.fixture_not_started, says the same).
    /// </summary>
    public static readonly IReadOnlySet<short> NotStartedStates = new HashSet<short> { 1, 13, 16 };

    public static bool IsNotStarted(short? stateId) => stateId is null || NotStartedStates.Contains(stateId.Value);

    /// <summary>Finished with a result: full time, after extra time or after penalties (Man of the Match opens).</summary>
    public static bool IsFinished(short? stateId) => stateId is FullTime or AfterExtraTime or AfterPenalties;

    public static MatchState For(short? stateId)
    {
        if (stateId is null) return new MatchState(null, "NONE", MatchStatus.Scheduled, false, false, false);
        return Known.TryGetValue(stateId.Value, out var state)
            ? state
            : new MatchState(stateId, "UNKNOWN", MatchStatus.Unknown, false, false, false);
    }
}

/// <summary>football.match_events.type_id (touchline-api Business/SportmonksCodes.cs).</summary>
public static class EventTypes
{
    public const short Var = 10;
    public const short Goal = 14;
    public const short OwnGoal = 15;
    public const short PenaltyScored = 16;
    public const short PenaltyMissed = 17;
    public const short Substitution = 18;
    public const short YellowCard = 19;
    public const short RedCard = 20;
    public const short SecondYellowRed = 21;
}
