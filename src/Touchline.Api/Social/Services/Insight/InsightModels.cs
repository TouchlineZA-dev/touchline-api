namespace Touchline.Api.Social.Services.Insight;

/// <summary>
/// The fan pick split. Counts and percentages are null until there are enough counted picks, and before kickoff they're
/// shown only to fans who have picked (notEnoughPicks says which). total is every pick, countedTotal the ones that count
/// publicly (accounts old enough).
/// </summary>
public sealed record PickSummary(int Total, int CountedTotal, int? Home, int? Draw, int? Away, int? HomePct, int? DrawPct, int? AwayPct,
    string? MyPick, bool Locked, bool NotEnoughPicks);

/// <summary>match_result Calls weighted by tier: callCount Calls, the weighted split and the side they lean to.</summary>
public sealed record CallersSummary(int CallCount, int? HomePct, int? DrawPct, int? AwayPct, string? Leans);

/// <summary>A past meeting; result is W/D/L for this fixture's home team.</summary>
public sealed record MeetingView(int FixtureId, DateTimeOffset? Kickoff, string HomeTeam, string AwayTeam, short HomeScore, short AwayScore, string Result);

public sealed record HeadToHeadView(IReadOnlyList<MeetingView> Meetings, int HomeWins, int Draws, int AwayWins);

/// <summary>The last decided results, newest first, for each team (W/D/L).</summary>
public sealed record FormView(IReadOnlyList<string> Home, IReadOnlyList<string> Away);

/// <summary>Activity around the match: posts in its thread, Calls on it and distinct fans who posted, called or picked.</summary>
public sealed record BuzzView(int Posts, int Calls, int Fans);

public sealed record SharesView(int HomePct, int DrawPct, int AwayPct);

/// <summary>After full time: the score, what it counts as (home, draw, away or void) and how many counted fan picks got it right.</summary>
public sealed record ResultView(short? HomeScore, short? AwayScore, string Outcome, int? FansCalledItPct);

/// <summary>
/// GET /fixtures/{id}/insight. Football stats and fan opinion only. After kickoff the picks, callers and estimate come
/// from the signed kickoff snapshot (fromSnapshot, snapshotAt).
/// </summary>
public sealed record InsightView(int FixtureId, string HomeTeam, string AwayTeam, int? HomeTeamId, int? AwayTeamId, string? Competition,
    DateTimeOffset? Kickoff, short? StateId, PickSummary Picks, CallersSummary Callers, HeadToHeadView HeadToHead, FormView Form, BuzzView Buzz,
    SharesView? StatsEstimate, ResultView? Result, bool FromSnapshot, DateTimeOffset? SnapshotAt, long? SnapshotId)
{
    /// <summary>The half-time switch picture (023), once the match has reached half-time; null before, or before 023 is live.</summary>
    public HalftimeView? Halftime { get; init; }
}

/// <summary>PUT /fixtures/{id}/pick: the pick stored and the insight as the caller now sees it.</summary>
public sealed record PickResult(int FixtureId, string Pick, InsightView Insight);

public sealed record CalibrationBucketView(decimal From, decimal To, int Count, decimal? MeanPredicted, decimal? ObservedRate);

public sealed record SourceTrackRecord(string Name, string Label, int Matches, decimal? HitRate, decimal? Brier, IReadOnlyList<CalibrationBucketView> Calibration);

/// <summary>GET /insight/track-record: how each source did over decided matches with a kickoff snapshot (void matches left out).</summary>
public sealed record TrackRecordView(int? SeasonId, int? CompetitionId, int Matches, IReadOnlyList<SourceTrackRecord> Sources);
