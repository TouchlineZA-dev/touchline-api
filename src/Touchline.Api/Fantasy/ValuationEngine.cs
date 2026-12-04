using Touchline.Api.Business;

namespace Touchline.Api.Fantasy;

/// <summary>
/// Configuration for TouchlineZA's R100m PVI valuation engine and affordability simulator.
/// </summary>
public sealed record ValuationSettings
{
    public string ValuationVersion { get; init; } = "v2.0-r100m-pvi";
    public decimal Budget { get; init; } = 100.0m;
    public decimal PriceStep { get; init; } = 0.1m;
    public decimal BasePriceMin { get; init; } = 1.5m;
    public decimal BasePriceSpan { get; init; } = 14.5m;
    public double BasePriceExponent { get; init; } = 1.6;
    public int MaxPlayersPerClub { get; init; } = 3;
    public int InsufficientDataMinAppearances { get; init; } = 3;
    public int RecentFormWindowMatches { get; init; } = 5;
    public int SeasonMatchesPerClub { get; init; } = 30;
    public int SimulationSquadCount { get; init; } = 5000;
    public int SimulationSeed { get; init; } = 20261201;

    public decimal ProvisionalGkMultiplier { get; init; } = 0.55m;
    public decimal ProvisionalDefMultiplier { get; init; } = 0.75m;
    public decimal ProvisionalMidMultiplier { get; init; } = 0.85m;
    public decimal ProvisionalAttMultiplier { get; init; } = 1.00m;
}

/// <summary>
/// Single competitive match performance record for a player, built strictly from real observed data.
/// Never fabricate missing events; unrecorded metrics stay 0.
/// </summary>
public sealed record ValuationMatchStat
{
    public DateTimeOffset MatchDateUtc { get; init; }
    public bool Started { get; init; }
    public int Minutes { get; init; }

    // Attacking
    public int Goals { get; init; }
    public int Assists { get; init; }
    public int ShotsOnTarget { get; init; }
    public int ShotsOffTarget { get; init; }
    public int ShotsBlocked { get; init; }
    public int HitWoodwork { get; init; }
    public int KeyPasses { get; init; }
    public int BigChancesCreated { get; init; }
    public int SuccessfulDribbles { get; init; }

    // Defensive
    public int Tackles { get; init; }
    public int Interceptions { get; init; }
    public int Clearances { get; init; }
    public int AerialDuelsWon { get; init; }
    public int BallRecoveries { get; init; }
    public bool CleanSheet { get; init; }

    // Goalkeeping
    public int Saves { get; init; }
    public int PenaltySaves { get; init; }
    public decimal GoalsPrevented { get; init; }

    // Negative / Penalties
    public int YellowCards { get; init; }
    public int RedCards { get; init; }
    public int FoulsCommitted { get; init; }
    public int Offsides { get; init; }
    public int OwnGoals { get; init; }
    public int ErrorsLeadingToGoal { get; init; }
}

public sealed record ValuationPlayerInput(
    int PlayerId,
    string Name,
    Position Position,
    int? ClubId,
    string? ClubName,
    bool Available,
    int ClubMatchesObserved,
    IReadOnlyList<ValuationMatchStat> Matches,
    decimal? AdminOverridePrice = null);

public sealed record PlayerValuationRow(
    int Rank,
    int PlayerId,
    string Name,
    int? ClubId,
    string? ClubName,
    Position Position,
    int Appearances,
    int Starts,
    int TotalMinutes,
    decimal? FormRating,
    decimal ExpectedPoints,
    decimal NormalizedExpectedPoints,
    decimal TeamImportanceScore,
    decimal ConsistencyScore,
    decimal RecentFormScore,
    decimal MinutesProbability,
    decimal PositionScarcityScore,
    decimal PlayerValueIndex,
    decimal BasePrice,
    decimal ProvisionalCalibratedPrice,
    decimal FinalFantasyPrice,
    bool InsufficientData,
    bool PriceOverridden);

public sealed record PositionalPriceSummary(
    Position Position,
    int RequiredSquadSlots,
    int TotalPlayers,
    int RatedPlayers,
    int InsufficientDataPlayers,
    decimal MinPrice,
    decimal MaxPrice,
    decimal AveragePrice,
    decimal MedianPrice,
    decimal ProvisionalMultiplier,
    decimal CalibratedMultiplier,
    decimal SlotSharePct,
    decimal SimulatedSpendSharePct);

public sealed record SimulatedSquadSample(
    string Strategy,
    decimal TotalCost,
    decimal RemainingBudget,
    decimal TotalProjectedPoints,
    decimal AveragePvi,
    IReadOnlyList<string> PlayerSummaries);

public sealed record AffordabilitySimulationReport(
    decimal Budget,
    int SimulatedSquadsRequested,
    int ValidSquadsGenerated,
    int AffordableSquadsCount,
    decimal AffordableSquadsPct,
    decimal MinSquadCost,
    decimal MedianSquadCost,
    decimal MeanSquadCost,
    decimal P90SquadCost,
    decimal MaxSquadCost,
    decimal CheapestCompetitiveSquadCost,
    decimal AllStars15Cost,
    bool CalibrationAdjusted,
    string CalibrationNotes,
    bool Passed,
    IReadOnlyList<string> Checks,
    IReadOnlyList<SimulatedSquadSample> SampleAffordableSquads);

public sealed record ValuationEngineReport(
    string ValuationVersion,
    DateTimeOffset GeneratedAtUtc,
    decimal Budget,
    int TotalPlayers,
    int RatedPlayers,
    int InsufficientDataPlayersCount,
    IReadOnlyList<PlayerValuationRow> Players,
    IReadOnlyList<PositionalPriceSummary> PositionalComparison,
    IReadOnlyList<PlayerValuationRow> Top20MostExpensive,
    IReadOnlyList<PlayerValuationRow> Top20BestBudget,
    IReadOnlyList<PlayerValuationRow> InsufficientDataPlayers,
    AffordabilitySimulationReport Affordability);

/// <summary>
/// Pure, deterministic TouchlineZA R100m Fantasy Player Valuation Engine.
/// No database access — receives real match statistics and outputs PVI, calibrated prices,
/// 5,000-squad affordability verification, and analytical reports.
/// </summary>
public sealed class ValuationEngine(FantasyRules fantasyRules, ValuationSettings? settings = null)
{
    private readonly ValuationSettings _settings = settings ?? new ValuationSettings();

    // TouchlineZA event rating weights (Rating = 6.0 + A + D + G + P)
    public static decimal ComputeMatchRating(ValuationMatchStat m, Position position)
    {
        var a = m.Goals * 1.50m
              + m.Assists * 1.00m
              + m.ShotsOnTarget * 0.30m
              + m.ShotsOffTarget * 0.05m
              + m.ShotsBlocked * 0.10m
              + m.HitWoodwork * 0.40m
              + m.KeyPasses * 0.35m
              + m.BigChancesCreated * 0.35m
              + m.SuccessfulDribbles * 0.10m;

        var cleanSheetPts = m.CleanSheet && position is Position.GK or Position.DEF ? 0.80m : 0m;
        var d = m.Tackles * 0.25m
              + m.Interceptions * 0.20m
              + m.Clearances * 0.15m
              + m.AerialDuelsWon * 0.15m
              + m.BallRecoveries * 0.10m
              + cleanSheetPts;

        var g = position == Position.GK
            ? m.Saves * 0.35m + m.PenaltySaves * 1.50m + Math.Max(0m, m.GoalsPrevented) * 0.30m
            : 0m;

        var p = m.YellowCards * -0.40m
              + m.RedCards * -1.50m
              + m.FoulsCommitted * -0.05m
              + m.Offsides * -0.10m
              + m.OwnGoals * -1.50m
              + m.ErrorsLeadingToGoal * -1.50m;

        return Math.Round(6.0m + a + d + g + p, 2);
    }

    /// <summary>Position-specific Touchline fantasy points for a single match.</summary>
    public decimal ComputeMatchFantasyPoints(ValuationMatchStat m, Position position)
    {
        var appearance = m.Started && m.Minutes >= 85
            ? fantasyRules.FullMatchPoints
            : (m.Minutes >= fantasyRules.AppearanceMinMinutes ? fantasyRules.AppearancePoints : 0);

        // Position-specific goal & clean sheet weighting
        var goalPoints = position switch
        {
            Position.GK => m.Goals * (fantasyRules.GoalPoints + 2),
            Position.DEF => m.Goals * (fantasyRules.GoalPoints + 1),
            _ => m.Goals * fantasyRules.GoalPoints,
        };
        var assistPoints = fantasyRules.AssistsEnabled ? m.Assists * fantasyRules.AssistPoints : 0;
        var csPoints = position is Position.GK or Position.DEF && m.CleanSheet && m.Minutes >= fantasyRules.CleanSheetMinMinutes
            ? fantasyRules.CleanSheetPoints
            : 0;
        var saveBonus = position == Position.GK ? (m.Saves / 3m) + (m.PenaltySaves * 3m) : 0m;
        var eventBonus = m.ShotsOnTarget * 0.15m + m.KeyPasses * 0.20m + m.BigChancesCreated * 0.30m
                       + (m.Tackles + m.Interceptions) * 0.10m + m.Clearances * 0.05m;

        var cards = m.YellowCards * fantasyRules.YellowCardPoints
                  + m.RedCards * fantasyRules.RedCardPoints
                  + m.OwnGoals * fantasyRules.OwnGoalPoints;

        return appearance + goalPoints + assistPoints + csPoints + saveBonus + eventBonus + cards;
    }

    public static decimal RoundPrice(decimal price, decimal step = 0.1m) =>
        Math.Max(step, step * Math.Round(price / step, MidpointRounding.AwayFromZero));

    public decimal BasePriceFromPvi(decimal pvi)
    {
        var clamped = Math.Clamp((double)pvi, 0.0, 100.0);
        var raw = _settings.BasePriceMin + _settings.BasePriceSpan * (decimal)Math.Pow(clamped / 100.0, _settings.BasePriceExponent);
        return RoundPrice(raw, _settings.PriceStep);
    }

    public ValuationEngineReport Evaluate(IReadOnlyList<ValuationPlayerInput> rawInputs, DateTimeOffset generatedAtUtc)
    {
        var inputs = rawInputs
            .Where(x => x.Position != Position.Unknown)
            .OrderBy(x => x.PlayerId)
            .ToList();

        if (inputs.Count == 0)
        {
            return new ValuationEngineReport(
                _settings.ValuationVersion,
                generatedAtUtc,
                _settings.Budget,
                0, 0, 0,
                [], [], [], [], [],
                new AffordabilitySimulationReport(_settings.Budget, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false, "No players provided.", false, [], []));
        }

        // Step 1: Extract real raw metrics per player (no fabrication for players with 0 appearances)
        var rawMetrics = inputs.Select(p =>
        {
            var orderedMatches = p.Matches.OrderByDescending(m => m.MatchDateUtc).ToList();
            var apps = orderedMatches.Count;
            var starts = orderedMatches.Count(m => m.Started);
            var minutes = orderedMatches.Sum(m => Math.Max(0, m.Minutes));
            var ratings = orderedMatches.Select(m => ComputeMatchRating(m, p.Position)).ToList();
            var matchPts = orderedMatches.Select(m => ComputeMatchFantasyPoints(m, p.Position)).ToList();

            decimal? formRating = apps == 0 ? null : Math.Round(ratings.Take(_settings.RecentFormWindowMatches).Average(), 2);

            // Projected season expected points: shrinks low-appearance sample gently toward modest starter baseline (k=4 matches)
            // Players with 0 appearances get 0 expected points (never assumed to be starters).
            decimal projectedSeasonPts = 0m;
            if (apps > 0)
            {
                var clubMatches = Math.Max(p.ClubMatchesObserved, apps);
                var ptsPerAppearance = matchPts.Average();
                var appearanceRate = Math.Clamp((decimal)apps / clubMatches, 0m, 1m);
                var expectedApps = appearanceRate * _settings.SeasonMatchesPerClub;
                var reliability = (decimal)apps / (apps + 3m);
                projectedSeasonPts = Math.Round(ptsPerAppearance * expectedApps * (0.45m + 0.55m * reliability), 2);
            }

            // Team importance raw: start rate + attacking/goalkeeping share signal
            decimal rawImportance = 0m;
            if (apps > 0)
            {
                var clubMatches = Math.Max(p.ClubMatchesObserved, apps);
                var startRate = Math.Clamp((decimal)starts / clubMatches, 0m, 1m);
                var involvementPerApp = orderedMatches.Sum(m => m.Goals * 1.5m + m.Assists + m.KeyPasses * 0.4m + m.Saves * 0.35m + (m.CleanSheet && p.Position is Position.GK or Position.DEF ? 0.8m : 0m)) / apps;
                rawImportance = startRate * 0.65m + Math.Min(1m, involvementPerApp / 2.2m) * 0.35m;
            }

            // Consistency raw: positive-rating hit rate * sample reliability * variance penalty
            decimal rawConsistency = 0m;
            if (apps >= 2)
            {
                var positiveShare = (decimal)ratings.Count(r => r >= 6.0m) / apps;
                var meanR = ratings.Average();
                var variance = ratings.Select(r => (r - meanR) * (r - meanR)).Average();
                var stability = 1m / (1m + variance);
                var sampleWeight = Math.Min(1m, apps / 5m);
                rawConsistency = (positiveShare * 0.65m + stability * 0.35m) * sampleWeight;
            }
            else if (apps == 1)
            {
                rawConsistency = ratings[0] >= 6.0m ? 0.25m : 0.10m;
            }

            // Recent form raw: last 5 appearances shrunk toward neutral 6.0 when < 5 apps
            decimal rawRecentForm = 0m;
            if (apps > 0)
            {
                var recent = ratings.Take(_settings.RecentFormWindowMatches).ToList();
                var shrunkForm = (recent.Sum() + (5 - recent.Count) * 6.0m) / 5m;
                // Map [4.8, 8.8] -> [0, 1]
                rawRecentForm = Math.Clamp((shrunkForm - 4.8m) / 4.0m, 0m, 1m);
            }

            // Minutes probability raw: observed minutes / max club minutes + start ratio
            decimal rawMinutesProb = 0m;
            if (apps > 0)
            {
                var clubMatches = Math.Max(p.ClubMatchesObserved, apps);
                var minRatio = Math.Clamp((decimal)minutes / (clubMatches * 90m), 0m, 1m);
                var startRatio = Math.Clamp((decimal)starts / clubMatches, 0m, 1m);
                rawMinutesProb = minRatio * 0.7m + startRatio * 0.3m;
            }

            return new
            {
                Input = p,
                Apps = apps,
                Starts = starts,
                Minutes = minutes,
                FormRating = formRating,
                ProjectedSeasonPts = projectedSeasonPts,
                RawImportance = rawImportance,
                RawConsistency = rawConsistency,
                RawRecentForm = rawRecentForm,
                RawMinutesProb = rawMinutesProb,
                InsufficientData = apps < _settings.InsufficientDataMinAppearances,
            };
        }).ToList();

        // Step 2: Normalize 5 player-level factors deterministically to 0..100
        // Use the 96th-percentile active EFP as the 100-score ceiling so a single extreme hot streak
        // doesn't compress the entire starter pool downward.
        var activeEfps = rawMetrics.Where(m => m.Apps > 0 && m.ProjectedSeasonPts > 0).Select(m => m.ProjectedSeasonPts).OrderBy(x => x).ToList();
        var refEfp = activeEfps.Count > 0 ? activeEfps[(int)Math.Floor((activeEfps.Count - 1) * 0.96)] : 1m;
        var maxImp = rawMetrics.Max(m => m.RawImportance);
        var maxCon = rawMetrics.Max(m => m.RawConsistency);
        var maxMin = rawMetrics.Max(m => m.RawMinutesProb);

        // Compute Position Scarcity (5%): scarcity of high-performing options relative to squad demand
        var activeCountByPos = PositionNames.Playable.ToDictionary(
            pos => pos,
            pos => Math.Max(1, rawMetrics.Count(m => m.Input.Position == pos && m.Apps >= _settings.InsufficientDataMinAppearances)));
        var demandRatioByPos = new Dictionary<Position, decimal>();
        foreach (var pos in PositionNames.Playable)
        {
            var slots = fantasyRules.SquadCount(pos);
            demandRatioByPos[pos] = (decimal)slots / activeCountByPos[pos];
        }
        var minDemandRatio = demandRatioByPos.Values.Min();
        var maxDemandRatio = demandRatioByPos.Values.Max();

        var preCalibrated = rawMetrics.Select(m =>
        {
            decimal efpScore = m.Apps == 0 || refEfp <= 0 ? 0m : Math.Round(Math.Clamp(m.ProjectedSeasonPts / refEfp * 100m, 0m, 100m), 2);
            decimal tiScore = m.Apps == 0 || maxImp <= 0 ? 0m : Math.Round(Math.Clamp(m.RawImportance / maxImp * 100m, 0m, 100m), 2);
            decimal conScore = m.Apps == 0 || maxCon <= 0 ? 0m : Math.Round(Math.Clamp(m.RawConsistency / maxCon * 100m, 0m, 100m), 2);
            decimal rfScore = m.Apps == 0 ? 0m : Math.Round(Math.Clamp(m.RawRecentForm * 100m, 0m, 100m), 2);
            decimal ptScore = m.Apps == 0 || maxMin <= 0 ? 0m : Math.Round(Math.Clamp(m.RawMinutesProb / maxMin * 100m, 0m, 100m), 2);

            decimal psScore = maxDemandRatio <= minDemandRatio
                ? 50m
                : Math.Round(25m + 75m * (demandRatioByPos[m.Input.Position] - minDemandRatio) / (maxDemandRatio - minDemandRatio), 2);

            var pvi = Math.Round(
                efpScore * 0.35m
                + tiScore * 0.20m
                + conScore * 0.15m
                + rfScore * 0.15m
                + ptScore * 0.10m
                + psScore * 0.05m,
                2);

            var basePrice = BasePriceFromPvi(pvi);

            return new
            {
                Metric = m,
                EfpScore = efpScore,
                TiScore = tiScore,
                ConScore = conScore,
                RfScore = rfScore,
                PtScore = ptScore,
                PsScore = psScore,
                Pvi = pvi,
                BasePrice = basePrice,
            };
        }).ToList();

        // Step 3: Provisional positional multipliers + R100m affordability simulation & auto-calibration
        var provisionalMultipliers = new Dictionary<Position, decimal>
        {
            [Position.GK] = _settings.ProvisionalGkMultiplier,
            [Position.DEF] = _settings.ProvisionalDefMultiplier,
            [Position.MID] = _settings.ProvisionalMidMultiplier,
            [Position.ATT] = _settings.ProvisionalAttMultiplier,
        };

        var calibratedMultipliers = new Dictionary<Position, decimal>(provisionalMultipliers);
        var calibrationNotes = new List<string>();
        var calibrationAdjusted = false;

        List<PlayerValuationRow> BuildRows(Dictionary<Position, decimal> mults)
        {
            var unordered = preCalibrated.Select(x =>
            {
                var pos = x.Metric.Input.Position;
                var provisionalPrice = RoundPrice(x.BasePrice * provisionalMultipliers[pos], _settings.PriceStep);
                var calibratedPrice = RoundPrice(x.BasePrice * mults[pos], _settings.PriceStep);
                var overridden = x.Metric.Input.AdminOverridePrice is not null;
                var finalPrice = overridden ? x.Metric.Input.AdminOverridePrice!.Value : calibratedPrice;

                return new PlayerValuationRow(
                    Rank: 0,
                    PlayerId: x.Metric.Input.PlayerId,
                    Name: x.Metric.Input.Name,
                    ClubId: x.Metric.Input.ClubId,
                    ClubName: x.Metric.Input.ClubName,
                    Position: pos,
                    Appearances: x.Metric.Apps,
                    Starts: x.Metric.Starts,
                    TotalMinutes: x.Metric.Minutes,
                    FormRating: x.Metric.FormRating,
                    ExpectedPoints: x.Metric.ProjectedSeasonPts,
                    NormalizedExpectedPoints: x.EfpScore,
                    TeamImportanceScore: x.TiScore,
                    ConsistencyScore: x.ConScore,
                    RecentFormScore: x.RfScore,
                    MinutesProbability: x.PtScore,
                    PositionScarcityScore: x.PsScore,
                    PlayerValueIndex: x.Pvi,
                    BasePrice: x.BasePrice,
                    ProvisionalCalibratedPrice: provisionalPrice,
                    FinalFantasyPrice: finalPrice,
                    InsufficientData: x.Metric.InsufficientData,
                    PriceOverridden: overridden);
            })
            .OrderByDescending(r => r.FinalFantasyPrice)
            .ThenByDescending(r => r.PlayerValueIndex)
            .ThenBy(r => r.Name)
            .Select((r, idx) => r with { Rank = idx + 1 })
            .ToList();

            return unordered;
        }

        var currentRows = BuildRows(calibratedMultipliers);
        var sim = RunAffordabilitySimulation(currentRows, false, "Provisional multipliers evaluated.");

        // Calibrate multipliers globally/positionally across the entire pool (never tweaking individual players)
        // if provisional multipliers leave the median competitive squad over budget (> R96m) or severely underpriced (< R60m),
        // or if one position's spend share deviates dramatically from its slot share.
        for (var pass = 0; pass < 8; pass++)
        {
            if (sim.Passed && sim.AffordableSquadsPct >= 70m && sim.MedianSquadCost >= 72m && sim.MedianSquadCost <= 96m)
            {
                break;
            }

            if (sim.ValidSquadsGenerated == 0) break;

            calibrationAdjusted = true;
            var targetMedian = 86.0m; // healthy sweet-spot leaving room for 2-3 upgrades/transfers under R100m
            var factor = Math.Clamp(targetMedian / Math.Max(1m, sim.MedianSquadCost), 0.70m, 1.35m);

            foreach (var pos in PositionNames.Playable)
            {
                var (minM, maxM) = pos switch
                {
                    Position.GK => (0.45m, 0.78m),
                    Position.DEF => (0.60m, 0.95m),
                    Position.MID => (0.70m, 1.10m),
                    Position.ATT => (0.80m, 1.15m),
                    _ => (0.50m, 1.15m),
                };
                var updated = Math.Round(calibratedMultipliers[pos] * factor, 3);
                calibratedMultipliers[pos] = Math.Clamp(updated, minM, maxM);
            }

            calibrationNotes.Add($"Pass {pass + 1}: median cost {sim.MedianSquadCost:F1}m -> scaled positional multipliers by {factor:F3}.");
            currentRows = BuildRows(calibratedMultipliers);
            sim = RunAffordabilitySimulation(currentRows, calibrationAdjusted, string.Join(" ", calibrationNotes));
        }

        if (!calibrationAdjusted)
        {
            calibrationNotes.Add($"Provisional multipliers (GK={provisionalMultipliers[Position.GK]}, DEF={provisionalMultipliers[Position.DEF]}, MID={provisionalMultipliers[Position.MID]}, ATT={provisionalMultipliers[Position.ATT]}) passed R100m affordability simulation directly.");
            sim = sim with { CalibrationNotes = string.Join(" ", calibrationNotes) };
        }

        // Positional comparison
        var posSummaries = PositionNames.Playable.Select(pos =>
        {
            var group = currentRows.Where(r => r.Position == pos).OrderBy(r => r.FinalFantasyPrice).ToList();
            var slots = fantasyRules.SquadCount(pos);
            var median = group.Count == 0
                ? 0m
                : group.Count % 2 == 1
                    ? group[group.Count / 2].FinalFantasyPrice
                    : Math.Round((group[group.Count / 2 - 1].FinalFantasyPrice + group[group.Count / 2].FinalFantasyPrice) / 2m, 2);

            var avgPrice = group.Count == 0 ? 0m : Math.Round(group.Average(r => r.FinalFantasyPrice), 2);
            var totalAvgSquadSpend = PositionNames.Playable.Sum(p2 =>
            {
                var g2 = currentRows.Where(r => r.Position == p2).ToList();
                return fantasyRules.SquadCount(p2) * (g2.Count == 0 ? 0m : g2.Average(x => x.FinalFantasyPrice));
            });
            var posSpendShare = totalAvgSquadSpend <= 0 ? 0m : Math.Round((slots * avgPrice) / totalAvgSquadSpend * 100m, 1);

            return new PositionalPriceSummary(
                Position: pos,
                RequiredSquadSlots: slots,
                TotalPlayers: group.Count,
                RatedPlayers: group.Count(r => !r.InsufficientData),
                InsufficientDataPlayers: group.Count(r => r.InsufficientData),
                MinPrice: group.Count == 0 ? 0m : group.First().FinalFantasyPrice,
                MaxPrice: group.Count == 0 ? 0m : group.Last().FinalFantasyPrice,
                AveragePrice: avgPrice,
                MedianPrice: median,
                ProvisionalMultiplier: provisionalMultipliers[pos],
                CalibratedMultiplier: calibratedMultipliers[pos],
                SlotSharePct: Math.Round((decimal)slots / fantasyRules.SquadSize * 100m, 1),
                SimulatedSpendSharePct: posSpendShare);
        }).ToList();

        var top20Expensive = currentRows.Take(20).ToList();

        // Top 20 best budget players: active players (or >=2 apps) priced at or below positional median,
        // ranked by PVI per Rand (value efficiency)
        var medianByPos = posSummaries.ToDictionary(s => s.Position, s => s.MedianPrice);
        var top20Budget = currentRows
            .Where(r => r.Appearances >= 2 && r.FinalFantasyPrice <= Math.Max(4.5m, medianByPos[r.Position]))
            .OrderByDescending(r => r.FinalFantasyPrice <= 0 ? 0m : r.PlayerValueIndex / r.FinalFantasyPrice)
            .ThenByDescending(r => r.ExpectedPoints)
            .Take(20)
            .ToList();

        // Fallback if very small dataset has fewer than 20 players with >= 2 apps
        if (top20Budget.Count < 20)
        {
            var seen = top20Budget.Select(b => b.PlayerId).ToHashSet();
            top20Budget.AddRange(currentRows
                .Where(r => !seen.Contains(r.PlayerId) && r.Appearances > 0 && r.FinalFantasyPrice <= Math.Max(4.5m, medianByPos[r.Position]))
                .OrderByDescending(r => r.FinalFantasyPrice <= 0 ? 0m : r.PlayerValueIndex / r.FinalFantasyPrice)
                .Take(20 - top20Budget.Count));
        }

        var insufficient = currentRows
            .Where(r => r.InsufficientData)
            .OrderBy(r => r.ClubName ?? "")
            .ThenBy(r => r.Position)
            .ThenBy(r => r.Name)
            .ToList();

        return new ValuationEngineReport(
            ValuationVersion: _settings.ValuationVersion,
            GeneratedAtUtc: generatedAtUtc,
            Budget: _settings.Budget,
            TotalPlayers: currentRows.Count,
            RatedPlayers: currentRows.Count(r => !r.InsufficientData),
            InsufficientDataPlayersCount: insufficient.Count,
            Players: currentRows,
            PositionalComparison: posSummaries,
            Top20MostExpensive: top20Expensive,
            Top20BestBudget: top20Budget,
            InsufficientDataPlayers: insufficient,
            Affordability: sim);
    }

    private AffordabilitySimulationReport RunAffordabilitySimulation(
        IReadOnlyList<PlayerValuationRow> players,
        bool calibrationAdjusted,
        string calibrationNotes)
    {
        var rng = new Random(_settings.SimulationSeed);
        var byPos = PositionNames.Playable.ToDictionary(
            pos => pos,
            pos => players.Where(p => p.Position == pos).ToList());

        // Check minimum squad feasibility (15 players respecting max 3 per club)
        var cheapestCost = FindGreedySquadCost(byPos, ascending: true);
        var allStarsCost = FindGreedySquadCost(byPos, ascending: false);

        if (PositionNames.Playable.Any(pos => byPos[pos].Count < fantasyRules.SquadCount(pos)))
        {
            return new AffordabilitySimulationReport(
                _settings.Budget, _settings.SimulationSquadCount, 0, 0, 0m,
                0m, 0m, 0m, 0m, 0m, cheapestCost, allStarsCost,
                calibrationAdjusted, calibrationNotes, false,
                ["Insufficient players in one or more positions to form a 15-player squad."], []);
        }

        // Pre-split each position into tiers (Top 25%, Mid 50%, Budget bottom 50%)
        var tiers = PositionNames.Playable.ToDictionary(pos => pos, pos =>
        {
            var sorted = byPos[pos].OrderByDescending(p => p.FinalFantasyPrice).ThenByDescending(p => p.PlayerValueIndex).ToList();
            var topCount = Math.Max(1, sorted.Count / 4);
            var active = sorted.Where(p => p.Appearances > 0).ToList();
            if (active.Count < fantasyRules.SquadCount(pos)) active = sorted;
            var budgetPool = active.Skip(Math.Max(0, active.Count / 3)).ToList();
            if (budgetPool.Count < fantasyRules.SquadCount(pos)) budgetPool = sorted;
            return (All: sorted, Active: active, Top: sorted.Take(topCount).ToList(), Budget: budgetPool);
        });

        var costs = new List<decimal>(_settings.SimulationSquadCount);
        var affordableSamples = new List<SimulatedSquadSample>();
        var strategies = new[] { "Competitive Random", "Balanced Mix", "Stars + Budget Enablers", "Value-Driven" };

        for (var i = 0; i < _settings.SimulationSquadCount; i++)
        {
            var strategy = strategies[i % strategies.Length];
            var squad = TryBuildSimulatedSquad(tiers, strategy, rng);
            if (squad is null) continue;

            var cost = squad.Sum(p => p.FinalFantasyPrice);
            costs.Add(cost);

            if (cost <= _settings.Budget && affordableSamples.Count < 8 && squad.Average(p => (double)p.PlayerValueIndex) >= 15.0)
            {
                if (!affordableSamples.Any(s => s.Strategy == strategy) || affordableSamples.Count < 4)
                {
                    affordableSamples.Add(new SimulatedSquadSample(
                        Strategy: strategy,
                        TotalCost: cost,
                        RemainingBudget: Math.Round(_settings.Budget - cost, 1),
                        TotalProjectedPoints: Math.Round(squad.Sum(p => p.ExpectedPoints), 1),
                        AveragePvi: Math.Round(squad.Average(p => p.PlayerValueIndex), 2),
                        PlayerSummaries: squad
                            .OrderBy(p => p.Position)
                            .ThenByDescending(p => p.FinalFantasyPrice)
                            .Select(p => $"{p.Position}: {p.Name} ({p.ClubName ?? "Free"}) R{p.FinalFantasyPrice:F1}m")
                            .ToList()));
                }
            }
        }

        if (costs.Count == 0)
        {
            return new AffordabilitySimulationReport(
                _settings.Budget, _settings.SimulationSquadCount, 0, 0, 0m,
                0m, 0m, 0m, 0m, 0m, cheapestCost, allStarsCost,
                calibrationAdjusted, calibrationNotes, false,
                ["Simulation could not construct valid 15-player squads respecting club limits."], []);
        }

        costs.Sort();
        var affordableCount = costs.Count(c => c <= _settings.Budget);
        var affordablePct = Math.Round((decimal)affordableCount / costs.Count * 100m, 1);
        var medianCost = costs[costs.Count / 2];
        var meanCost = Math.Round(costs.Average(), 2);
        var p90Cost = costs[(int)(costs.Count * 0.90)];

        var checks = new List<string>();
        var minOk = cheapestCost <= _settings.Budget * 0.75m;
        var starsOk = allStarsCost > _settings.Budget || players.Count < 30;
        var affOk = affordablePct >= 65.0m;
        var midOk = medianCost <= _settings.Budget;

        checks.Add($"{(minOk ? "PASS" : "FAIL")}: Cheapest valid 15-player squad costs R{cheapestCost:F1}m (target <= R{_settings.Budget * 0.75m:F1}m).");
        checks.Add($"{(affOk ? "PASS" : "FAIL")}: {affordableCount}/{costs.Count} ({affordablePct:F1}%) simulated competitive squads fit within R{_settings.Budget:F1}m.");
        checks.Add($"{(midOk ? "PASS" : "FAIL")}: Median simulated squad cost is R{medianCost:F1}m (P90: R{p90Cost:F1}m, Range: R{costs[0]:F1}m–R{costs[^1]:F1}m).");
        checks.Add($"{(starsOk ? "PASS" : "WARN")}: Picking all 15 highest-priced players costs R{allStarsCost:F1}m (> R{_settings.Budget:F1}m forces meaningful trade-offs).");

        return new AffordabilitySimulationReport(
            Budget: _settings.Budget,
            SimulatedSquadsRequested: _settings.SimulationSquadCount,
            ValidSquadsGenerated: costs.Count,
            AffordableSquadsCount: affordableCount,
            AffordableSquadsPct: affordablePct,
            MinSquadCost: costs[0],
            MedianSquadCost: medianCost,
            MeanSquadCost: meanCost,
            P90SquadCost: p90Cost,
            MaxSquadCost: costs[^1],
            CheapestCompetitiveSquadCost: cheapestCost,
            AllStars15Cost: allStarsCost,
            CalibrationAdjusted: calibrationAdjusted,
            CalibrationNotes: calibrationNotes,
            Passed: minOk && affOk && midOk,
            Checks: checks,
            SampleAffordableSquads: affordableSamples);
    }

    private decimal FindGreedySquadCost(Dictionary<Position, List<PlayerValuationRow>> byPos, bool ascending)
    {
        var clubCounts = new Dictionary<int, int>();
        var total = 0m;
        foreach (var pos in PositionNames.Playable)
        {
            var need = fantasyRules.SquadCount(pos);
            var ordered = ascending
                ? byPos[pos].OrderBy(p => p.FinalFantasyPrice).ThenByDescending(p => p.PlayerValueIndex)
                : byPos[pos].OrderByDescending(p => p.FinalFantasyPrice).ThenByDescending(p => p.PlayerValueIndex);

            var picked = 0;
            foreach (var p in ordered)
            {
                if (picked == need) break;
                if (p.ClubId is { } cid && clubCounts.GetValueOrDefault(cid) >= _settings.MaxPlayersPerClub) continue;
                if (p.ClubId is { } cid2) clubCounts[cid2] = clubCounts.GetValueOrDefault(cid2) + 1;
                total += p.FinalFantasyPrice;
                picked++;
            }
            if (picked < need) return ascending ? 999m : 0m;
        }
        return total;
    }

    private List<PlayerValuationRow>? TryBuildSimulatedSquad(
        Dictionary<Position, (List<PlayerValuationRow> All, List<PlayerValuationRow> Active, List<PlayerValuationRow> Top, List<PlayerValuationRow> Budget)> tiers,
        string strategy,
        Random rng)
    {
        var chosen = new List<PlayerValuationRow>(15);
        var chosenIds = new HashSet<int>();
        var clubCounts = new Dictionary<int, int>();

        foreach (var pos in PositionNames.Playable)
        {
            var need = fantasyRules.SquadCount(pos);
            var t = tiers[pos];

            for (var slot = 0; slot < need; slot++)
            {
                IReadOnlyList<PlayerValuationRow> pool = strategy switch
                {
                    "Stars + Budget Enablers" when slot == 0 => t.Top,
                    "Stars + Budget Enablers" => t.Budget,
                    "Value-Driven" => t.Budget,
                    "Balanced Mix" when slot == 0 && pos is Position.MID or Position.ATT => t.Top,
                    "Balanced Mix" => t.Active,
                    _ => t.Active,
                };

                var pick = PickFromPool(pool, chosenIds, clubCounts, rng)
                        ?? PickFromPool(t.All, chosenIds, clubCounts, rng);
                if (pick is null) return null;

                chosen.Add(pick);
                chosenIds.Add(pick.PlayerId);
                if (pick.ClubId is { } cid)
                    clubCounts[cid] = clubCounts.GetValueOrDefault(cid) + 1;
            }
        }

        return chosen;
    }

    private PlayerValuationRow? PickFromPool(
        IReadOnlyList<PlayerValuationRow> pool,
        HashSet<int> chosenIds,
        Dictionary<int, int> clubCounts,
        Random rng)
    {
        if (pool.Count == 0) return null;
        for (var attempt = 0; attempt < 25; attempt++)
        {
            var candidate = pool[rng.Next(pool.Count)];
            if (chosenIds.Contains(candidate.PlayerId)) continue;
            if (candidate.ClubId is { } cid && clubCounts.GetValueOrDefault(cid) >= _settings.MaxPlayersPerClub) continue;
            return candidate;
        }
        // Deterministic fallback scan
        foreach (var candidate in pool)
        {
            if (chosenIds.Contains(candidate.PlayerId)) continue;
            if (candidate.ClubId is { } cid && clubCounts.GetValueOrDefault(cid) >= _settings.MaxPlayersPerClub) continue;
            return candidate;
        }
        return null;
    }
}
