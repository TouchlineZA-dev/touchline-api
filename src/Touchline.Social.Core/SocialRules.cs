namespace Touchline.Social.Core;

/// <summary>
/// Every tunable number for the social features, in one place (bound from the "Social" configuration
/// section). The defaults are the proposals in docs/PLAN.md; change them here, not in the code that uses them.
/// </summary>
public sealed class SocialRules
{
    public const string SectionName = "Social";

    // ---- Text limits (the database enforces the same maximums) ----
    public int ThreadTitleMaxLength { get; set; } = 120;
    public int PostMaxLength { get; set; } = 4000;
    public int MessageMaxLength { get; set; } = 500;
    public int ReportNoteMaxLength { get; set; } = 500;
    public int ModReasonMaxLength { get; set; } = 500;

    /// <summary>A post can be edited (as a new signed revision) for this long after it was published.</summary>
    public int EditWindowMinutes { get; set; } = 15;

    /// <summary>Replies are only one level deep: a reply to a reply attaches to the same top-level post.</summary>
    public int MaxRepliesPerPage { get; set; } = 100;

    // ---- Calls ----
    /// <summary>Points for a correct Call before the difficulty and confidence multipliers.</summary>
    public decimal BasePoints { get; set; } = 10m;
    public int MinConfidence { get; set; } = 50;
    public int MaxConfidence { get; set; } = 100;

    /// <summary>A Call whose fixture still has no final result this long after kickoff is voided.</summary>
    public int CallMaxWaitDays { get; set; } = 7;

    /// <summary>Accuracy is shown only after this many resolved (won or lost) Calls.</summary>
    public int MinResolvedForAccuracy { get; set; } = 10;

    // ---- Status ladder (Call Score thresholds; below MinResolvedForAccuracy everyone is a Rookie) ----
    public decimal CaptainScore { get; set; } = 50m;
    public decimal OracleScore { get; set; } = 150m;

    // ---- Live rooms ----
    /// <summary>Chat opens this many hours before kickoff.</summary>
    public int RoomOpensHoursBefore { get; set; } = 3;

    /// <summary>Chat closes (read-only) this many hours after kickoff.</summary>
    public int RoomClosesHoursAfterKickoff { get; set; } = 5;

    public int RoomHistoryPageSize { get; set; } = 50;
    public int PrivateRoomsPerUserPerFixture { get; set; } = 3;

    // Match Insight (migration 022)
    /// <summary>Picks from accounts younger than this are stored but not counted publicly (a guard against fake accounts).</summary>
    public int PickMinAccountAgeHours { get; set; } = 24;

    /// <summary>How long a fixture's public insight is cached.</summary>
    public int InsightCacheSeconds { get; set; } = 30;

    // Half-time switch and awards (migration 023)
    /// <summary>The half-time switch window closes this long after half-time was first seen, if the second half hasn't started.</summary>
    public int HalftimeWindowMinutes { get; set; } = 25;

    /// <summary>Man of the Match voting stays open this long after full time.</summary>
    public int MotmHours { get; set; } = 24;

    /// <summary>Man of the Weekend opens at the latest this long after the round's last full time.</summary>
    public int MotwMaxWaitHours { get; set; } = 72;

    /// <summary>Man of the Weekend voting stays open this long.</summary>
    public int MotwHours { get; set; } = 48;

    /// <summary>How long the match stats panel is cached.</summary>
    public int StatsCacheMinutes { get; set; } = 5;
}
