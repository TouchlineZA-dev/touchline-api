namespace Touchline.Social.Core.Insight;

/// <summary>Home/draw/away counts of counted picks.</summary>
public sealed record OutcomeCounts(int Home, int Draw, int Away)
{
    public int Total => Home + Draw + Away;

    public int For(string outcome) => outcome switch
    {
        Outcomes.Home => Home,
        Outcomes.Draw => Draw,
        Outcomes.Away => Away,
        _ => throw new ArgumentException($"Unknown outcome '{outcome}'.", nameof(outcome)),
    };

    public OutcomeCounts Move(string from, string to, int n = 1)
    {
        int Delta(string o) => (o == to ? n : 0) - (o == from ? n : 0);
        return new OutcomeCounts(Home + Delta(Outcomes.Home), Draw + Delta(Outcomes.Draw), Away + Delta(Outcomes.Away));
    }
}

/// <summary>Fans who moved from one pick to another at half-time.</summary>
public sealed record SwitchFlow(string From, string To, int Count);

/// <summary>The half-time picture: the counted split before and after switching, who switched and where they went.</summary>
public sealed record HalftimeTally(OutcomeCounts Before, OutcomeCounts After, int Switched, int? SwitchedPct, IReadOnlyList<SwitchFlow> Flows);

/// <summary>The half-time switch window and its maths (023).</summary>
public static class HalftimeRules
{
    public const int ReasonMinLength = 10;
    public const int ReasonMaxLength = 280;

    /// <summary>
    /// The window is open while the fixture is at half-time (state 3), from when half-time was first seen, for at most
    /// <paramref name="windowMinutes"/>. It closes when the second half starts or that time runs out, whichever is first.
    /// </summary>
    public static bool IsOpen(short? state, DateTimeOffset? openedAt, DateTimeOffset now, int windowMinutes) =>
        state == Football.MatchStates.HalfTime && openedAt is { } at && now < ClosesAt(at, windowMinutes);

    public static DateTimeOffset ClosesAt(DateTimeOffset openedAt, int windowMinutes) => openedAt.AddMinutes(Math.Max(0, windowMinutes));

    /// <summary>True once a window that opened has closed (the half-time snapshot is due).</summary>
    public static bool HasClosed(short? state, DateTimeOffset? openedAt, DateTimeOffset now, int windowMinutes) =>
        openedAt is { } at && (state != Football.MatchStates.HalfTime || now >= ClosesAt(at, windowMinutes));

    /// <summary>
    /// The counted split after the counted switches. Flows are listed home, draw, away by origin, then by destination;
    /// switchedPct is switches as a share of counted pre-match picks (whole percent), null with no counted picks.
    /// </summary>
    public static HalftimeTally Tally(OutcomeCounts before, IReadOnlyList<(string From, string To)> countedSwitches)
    {
        var after = before;
        foreach (var (from, to) in countedSwitches) after = after.Move(from, to);
        var flows = countedSwitches.GroupBy(s => (s.From, s.To))
            .Select(g => new SwitchFlow(g.Key.From, g.Key.To, g.Count()))
            .OrderBy(f => Order(f.From)).ThenBy(f => Order(f.To)).ToList();
        int? pct = before.Total == 0 ? null : (int)Math.Round(countedSwitches.Count * 100m / before.Total, MidpointRounding.AwayFromZero);
        return new HalftimeTally(before, after, countedSwitches.Count, pct, flows);
    }

    /// <summary>
    /// After full time: of the counted fans who switched, the share whose new pick was right; of those who stuck, the share
    /// whose pre-match pick was right. Null for an empty group or a void result.
    /// </summary>
    public static (int? SwitchersRightPct, int? StickersRightPct) Accuracy(IReadOnlyList<(string FinalPick, bool Switched)> countedFans, string? outcome)
    {
        if (outcome is null or MatchOutcome.Void) return (null, null);
        static int? Pct(IReadOnlyList<(string FinalPick, bool Switched)> group, string outcome) =>
            group.Count == 0 ? null : (int)Math.Round(group.Count(f => f.FinalPick == outcome) * 100m / group.Count, MidpointRounding.AwayFromZero);
        return (Pct(countedFans.Where(f => f.Switched).ToList(), outcome), Pct(countedFans.Where(f => !f.Switched).ToList(), outcome));
    }

    private static int Order(string outcome) => outcome switch { Outcomes.Home => 0, Outcomes.Draw => 1, _ => 2 };
}

/// <summary>A player's place in an award vote.</summary>
public sealed record AwardStanding(long PlayerId, int Votes, int Pct);

/// <summary>Winners (ties shared) and the top 3 of a Man of the Match or Man of the Weekend vote.</summary>
public sealed record AwardTally(int Counted, IReadOnlyList<AwardStanding> Standings, IReadOnlyList<long> Winners, IReadOnlyList<AwardStanding> Top3);

/// <summary>Man of the Match and Man of the Weekend rules (023).</summary>
public static class AwardRules
{
    /// <summary>
    /// Standings by counted votes (most first, then player id). Winners are every player on the top count, so a tie is
    /// shared; nobody wins a vote nobody cast. Percentages add up to 100 (largest remainders).
    /// </summary>
    public static AwardTally Tally(IReadOnlyDictionary<long, int> countedVotes)
    {
        var ordered = countedVotes.Where(kv => kv.Value > 0).OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).ToList();
        var pcts = Percentages(ordered.Select(kv => kv.Value).ToList());
        var standings = ordered.Select((kv, i) => new AwardStanding(kv.Key, kv.Value, pcts[i])).ToList();
        var top = standings.Count == 0 ? 0 : standings[0].Votes;
        var winners = standings.Where(s => s.Votes == top && top > 0).Select(s => s.PlayerId).ToList();
        return new AwardTally(standings.Sum(s => s.Votes), standings, winners, standings.Take(3).ToList());
    }

    /// <summary>Whole-number percentages of any number of counts, adding up to 100 (largest remainders, earlier first on ties).</summary>
    public static IReadOnlyList<int> Percentages(IReadOnlyList<int> counts)
    {
        var total = counts.Sum();
        if (total == 0) return counts.Select(_ => 0).ToList();
        var raw = counts.Select(c => c * 100m / total).ToArray();
        var floors = raw.Select(v => (int)Math.Floor(v)).ToArray();
        var left = 100 - floors.Sum();
        foreach (var i in Enumerable.Range(0, raw.Length).OrderByDescending(i => raw[i] - floors[i]).ThenBy(i => i).Take(left)) floors[i]++;
        return floors;
    }

    /// <summary>Man of the Match: open from full time for <paramref name="hours"/>.</summary>
    public static DateTimeOffset MotmClosesAt(DateTimeOffset fullTimeAt, int hours) => fullTimeAt.AddHours(Math.Max(0, hours));

    /// <summary>
    /// Man of the Weekend opens when every fixture in the round has a closed Man of the Match result (at the last one's
    /// close), or <paramref name="maxWaitHours"/> after the round's last full time, whichever is first. Null until the
    /// round has a full time.
    /// </summary>
    public static DateTimeOffset? MotwOpensAt(bool allResultsClosed, DateTimeOffset? lastResultClosedAt, DateTimeOffset? lastFullTimeAt, int maxWaitHours)
    {
        if (lastFullTimeAt is not { } ft) return null;
        var cap = ft.AddHours(Math.Max(0, maxWaitHours));
        return allResultsClosed && lastResultClosedAt is { } closed && closed < cap ? closed : cap;
    }

    public static DateTimeOffset MotwClosesAt(DateTimeOffset opensAt, int hours) => opensAt.AddHours(Math.Max(0, hours));
}
