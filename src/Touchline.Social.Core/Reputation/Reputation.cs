namespace Touchline.Social.Core.Reputation;

public enum Tier
{
    Rookie,
    Starter,
    Captain,
    Oracle,
}

/// <summary>A fan's Calls record for a period.</summary>
public sealed record CallRecord(int Won, int Lost, int Void, decimal Score)
{
    public int Resolved => Won + Lost;
}

/// <summary>
/// Status ladder: Rookie until <see cref="SocialRules.MinResolvedForAccuracy"/> Calls have been decided, so
/// one lucky Call doesn't make anyone an Oracle; then by Call Score.
/// </summary>
public static class ReputationRules
{
    public static Tier TierFor(CallRecord record, SocialRules rules)
    {
        if (record.Resolved < rules.MinResolvedForAccuracy) return Tier.Rookie;
        if (record.Score >= rules.OracleScore) return Tier.Oracle;
        if (record.Score >= rules.CaptainScore) return Tier.Captain;
        return Tier.Starter;
    }

    /// <summary>Won ÷ (won + lost), to 4 places; null until enough Calls have been decided.</summary>
    public static decimal? Accuracy(CallRecord record, SocialRules rules) =>
        record.Resolved < rules.MinResolvedForAccuracy
            ? null
            : Math.Round((decimal)record.Won / record.Resolved, 4, MidpointRounding.AwayFromZero);
}
