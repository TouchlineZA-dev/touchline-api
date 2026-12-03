namespace Touchline.Social.Core.Calls;

/// <summary>
/// The Call Score formula (docs/PLAN.md, "Reputation and incentives"):
///   correct: points = BasePoints × (1 + share of voters who disagreed at lock) × confidence
///   wrong:   points = −BasePoints × confidence
///   void:    0
/// Being right when the crowd is wrong pays more; overconfidence costs more. Confidence is 50-100%.
/// Worked example (BasePoints 10): 80% confident, 70% disagreed. Right: 10 × 1.70 × 0.80 = +13.60.
/// Wrong: −10 × 0.80 = −8.00. A safe Call only 10% disagreed with, right: 10 × 1.10 × 0.80 = +8.80.
/// </summary>
public static class CallScore
{
    public static decimal Points(CallOutcome outcome, int confidence, decimal disagreeShare, SocialRules rules)
    {
        if (confidence < rules.MinConfidence || confidence > rules.MaxConfidence)
            throw new ArgumentOutOfRangeException(nameof(confidence), $"Confidence must be {rules.MinConfidence}-{rules.MaxConfidence}.");
        if (disagreeShare is < 0m or > 1m)
            throw new ArgumentOutOfRangeException(nameof(disagreeShare), "The disagree share must be between 0 and 1.");

        var c = confidence / 100m;
        return outcome switch
        {
            CallOutcome.Won => Math.Round(rules.BasePoints * (1m + disagreeShare) * c, 2, MidpointRounding.AwayFromZero),
            CallOutcome.Lost => -Math.Round(rules.BasePoints * c, 2, MidpointRounding.AwayFromZero),
            _ => 0m,
        };
    }

    /// <summary>Share of votes that disagreed with the Call, rounded to 4 places; 0 when nobody voted.</summary>
    public static decimal DisagreeShare(int agree, int disagree)
    {
        if (agree < 0 || disagree < 0) throw new ArgumentOutOfRangeException(nameof(agree), "Vote counts can't be negative.");
        var total = agree + disagree;
        return total == 0 ? 0m : Math.Round((decimal)disagree / total, 4, MidpointRounding.AwayFromZero);
    }
}
