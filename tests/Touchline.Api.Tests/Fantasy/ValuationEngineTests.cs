using Touchline.Api.Business;
using Touchline.Api.Fantasy;

namespace Touchline.Api.Tests.Fantasy;

public class ValuationEngineTests
{
    private static readonly FantasyRules Rules = new();
    private readonly ValuationEngine _engine = new(Rules);

    [Fact]
    public void Event_rating_matches_touchlineza_weights()
    {
        var attMatch = new ValuationMatchStat
        {
            MatchDateUtc = DateTimeOffset.UtcNow,
            Started = true,
            Minutes = 90,
            Goals = 1,          // +1.50
            Assists = 1,        // +1.00
            ShotsOnTarget = 2,  // +0.60
            KeyPasses = 1,      // +0.35
            YellowCards = 1,    // -0.40
            FoulsCommitted = 2, // -0.10
        };

        // 6.0 + (1.50 + 1.00 + 0.60 + 0.35) + 0 + 0 + (-0.40 - 0.10) = 8.95
        Assert.Equal(8.95m, ValuationEngine.ComputeMatchRating(attMatch, Position.ATT));

        var gkMatch = new ValuationMatchStat
        {
            MatchDateUtc = DateTimeOffset.UtcNow,
            Started = true,
            Minutes = 90,
            CleanSheet = true,  // +0.80
            Saves = 4,          // +1.40
            PenaltySaves = 1,   // +1.50
        };

        // 6.0 + 0 + 0.80 + (1.40 + 1.50) + 0 = 9.70
        Assert.Equal(9.70m, ValuationEngine.ComputeMatchRating(gkMatch, Position.GK));
    }

    [Fact]
    public void Nonlinear_base_price_formula_rounds_to_100k_and_spans_1_5_to_16_0()
    {
        Assert.Equal(1.5m, _engine.BasePriceFromPvi(0m));
        Assert.Equal(16.0m, _engine.BasePriceFromPvi(100m));

        // At PVI = 50: 1.5 + 14.5 * 0.5^1.6 = 1.5 + 14.5 * 0.329877 = 6.283 -> 6.3
        Assert.Equal(6.3m, _engine.BasePriceFromPvi(50m));
    }

    [Fact]
    public void Zero_appearance_players_are_flagged_insufficient_with_no_fabricated_stats()
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var active = new ValuationPlayerInput(
            1, "Active Star", Position.ATT, 1, "Club A", true, 5,
            Enumerable.Range(0, 5).Select(i => new ValuationMatchStat
            {
                MatchDateUtc = now.AddDays(-i * 7),
                Started = true,
                Minutes = 90,
                Goals = 1,
                ShotsOnTarget = 2,
            }).ToList());

        var unused = new ValuationPlayerInput(
            2, "Unused Bench", Position.ATT, 1, "Club A", true, 5, []);

        var report = _engine.Evaluate([active, unused], now);

        var unusedRow = report.Players.Single(p => p.PlayerId == 2);
        Assert.True(unusedRow.InsufficientData);
        Assert.Null(unusedRow.FormRating);
        Assert.Equal(0m, unusedRow.ExpectedPoints);
        Assert.Equal(0m, unusedRow.MinutesProbability);
        Assert.Equal(0m, unusedRow.TeamImportanceScore);
        Assert.Equal(0m, unusedRow.RecentFormScore);
        Assert.Contains(report.InsufficientDataPlayers, p => p.PlayerId == 2);
    }

    [Fact]
    public void Engine_is_deterministic_and_passes_r100m_affordability_simulation()
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var rng = new Random(42);
        var inputs = new List<ValuationPlayerInput>();

        // Build a realistic 16-club PSL pool (~352 players: 32 GK, 112 DEF, 128 MID, 80 ATT)
        var id = 1;
        for (var club = 1; club <= 16; club++)
        {
            var posCounts = new[] { (Position.GK, 2), (Position.DEF, 7), (Position.MID, 8), (Position.ATT, 5) };
            foreach (var (pos, count) in posCounts)
            {
                for (var j = 0; j < count; j++)
                {
                    var apps = j == count - 1 ? 0 : rng.Next(2, 9);
                    var matches = Enumerable.Range(0, apps).Select(mIdx => new ValuationMatchStat
                    {
                        MatchDateUtc = now.AddDays(-mIdx * 7),
                        Started = j < 4 || rng.NextDouble() > 0.4,
                        Minutes = j < 4 ? 90 : rng.Next(20, 90),
                        Goals = pos == Position.ATT && j == 0 && mIdx % 2 == 0 ? 1 : (pos == Position.MID && j == 0 && mIdx % 3 == 0 ? 1 : 0),
                        Assists = pos is Position.MID or Position.ATT && rng.NextDouble() > 0.7 ? 1 : 0,
                        ShotsOnTarget = pos is Position.ATT or Position.MID ? rng.Next(0, 3) : 0,
                        KeyPasses = pos is Position.MID or Position.DEF ? rng.Next(0, 3) : 0,
                        CleanSheet = pos is Position.GK or Position.DEF && rng.NextDouble() > 0.6,
                        Saves = pos == Position.GK ? rng.Next(1, 6) : 0,
                        YellowCards = rng.NextDouble() > 0.85 ? 1 : 0,
                        FoulsCommitted = rng.Next(0, 3),
                    }).ToList();

                    inputs.Add(new ValuationPlayerInput(id++, $"Player {club}-{pos}-{j}", pos, club, $"Club {club}", true, 8, matches));
                }
            }
        }

        var r1 = _engine.Evaluate(inputs, now);
        var r2 = _engine.Evaluate(inputs, now);

        // Strict determinism
        Assert.Equal(r1.Players.Count, r2.Players.Count);
        for (var i = 0; i < r1.Players.Count; i++)
        {
            Assert.Equal(r1.Players[i].PlayerId, r2.Players[i].PlayerId);
            Assert.Equal(r1.Players[i].PlayerValueIndex, r2.Players[i].PlayerValueIndex);
            Assert.Equal(r1.Players[i].FinalFantasyPrice, r2.Players[i].FinalFantasyPrice);
        }

        // Affordability & balance assertions
        Assert.True(r1.Affordability.Passed, string.Join(" | ", r1.Affordability.Checks));
        Assert.True(r1.Affordability.AffordableSquadsPct >= 65m);
        Assert.True(r1.Affordability.MedianSquadCost <= 100.0m);
        Assert.True(r1.Affordability.CheapestCompetitiveSquadCost <= 75.0m);
        Assert.True(r1.Affordability.AllStars15Cost > 100.0m);
        Assert.Equal(20, r1.Top20MostExpensive.Count);
        Assert.Equal(20, r1.Top20BestBudget.Count);
        Assert.Equal(4, r1.PositionalComparison.Count);
    }
}
