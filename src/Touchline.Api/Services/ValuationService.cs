using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Touchline.Api.Business;
using Touchline.Api.Data;
using Touchline.Api.Fantasy;
using Touchline.Api.Models;

namespace Touchline.Api.Services;

/// <summary>
/// Database adapter for TouchlineZA's R100m Fantasy Player Valuation Engine (ValuationEngine.cs).
/// Loads real match facts from football.* and app.*, optionally enriches with football.player_fixture_stats
/// once sync migration V052 is applied, computes PVI + calibrated static prices + 5,000-squad affordability
/// simulation, and persists locked prices to app.player_valuations + app.player_prices.
/// </summary>
public sealed class ValuationService(
    TouchlineDbContext db,
    MatchFactsService facts,
    FootballService football,
    AvailabilityService availability,
    SchemaFeatures schema,
    IOptions<FantasyRules> options,
    TimeProvider time)
{
    private readonly FantasyRules _rules = options.Value;
    private readonly ValuationEngine _engine = new(options.Value);

    // Sportmonks lineups.details type IDs documented for V052 (football.player_fixture_stats)
    private static class StatTypes
    {
        public const short MinutesPlayed = 119;
        public const short Goals = 52;
        public const short Assists = 79;
        public const short ShotsOnTarget = 86;
        public const short ShotsOffTarget = 41;
        public const short ShotsBlocked = 58;
        public const short KeyPasses = 117;
        public const short BigChancesCreated = 580;
        public const short SuccessfulDribbles = 109;
        public const short Tackles = 78;
        public const short Interceptions = 100;
        public const short Clearances = 101;
        public const short AerialsWon = 107;
        public const short BallRecovery = 27271;
        public const short Saves = 57;
        public const short YellowCards = 84;
    }

    /// <summary>Dry run of the TouchlineZA R100m valuation + affordability simulation. Saves nothing.</summary>
    public Task<ValuationEngineReport> PreviewAsync(int seasonId, CancellationToken ct) =>
        RunAsync(seasonId, ct);

    /// <summary>
    /// Computes deterministic initial player valuations, saves them to app.player_valuations and app.player_prices,
    /// and sets price_locked = true so prices remain static for the rest of the season.
    /// </summary>
    public async Task<ValuationEngineReport> PublishAndLockAsync(int seasonId, CancellationToken ct)
    {
        if (!await schema.HasTableAsync("app", "player_valuations", ct))
        {
            throw new ConflictException("Apply docs/migrations/013_player_valuation_engine.sql before publishing locked valuations.", "Schema not ready");
        }

        if (await db.PlayerValuations.AnyAsync(v => v.SeasonId == seasonId && v.PriceLocked, ct))
        {
            throw new ConflictException(
                "Initial player prices are already published and locked for this season. Use PUT /api/v1/admin/players/{id}/price-override to correct an individual price with an audit record.",
                "Prices locked");
        }

        var report = await RunAsync(seasonId, ct);
        var now = time.GetUtcNow();

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        var existingPrices = (await db.PlayerPrices.AsTracking().Where(p => p.SeasonId == seasonId).ToListAsync(ct))
            .GroupBy(p => p.PlayerId).ToDictionary(g => g.Key, g => g.First());
        var existingVals = (await db.PlayerValuations.AsTracking().Where(v => v.SeasonId == seasonId).ToListAsync(ct))
            .GroupBy(v => v.PlayerId).ToDictionary(g => g.Key, g => g.First());

        foreach (var row in report.Players)
        {
            if (existingPrices.TryGetValue(row.PlayerId, out var priceRow))
            {
                priceRow.Price = row.FinalFantasyPrice;
            }
            else
            {
                db.PlayerPrices.Add(new PlayerPrice
                {
                    PlayerId = row.PlayerId,
                    SeasonId = seasonId,
                    Price = row.FinalFantasyPrice,
                });
            }

            if (existingVals.TryGetValue(row.PlayerId, out var valRow))
            {
                ApplyRecord(valRow, row, report.ValuationVersion, now);
            }
            else
            {
                var record = new PlayerValuationRecord
                {
                    PlayerId = row.PlayerId,
                    SeasonId = seasonId,
                };
                ApplyRecord(record, row, report.ValuationVersion, now);
                db.PlayerValuations.Add(record);
            }
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return report;
    }

    private static void ApplyRecord(PlayerValuationRecord target, PlayerValuationRow row, string version, DateTimeOffset now)
    {
        target.FantasyPrice = row.FinalFantasyPrice;
        target.BasePrice = row.BasePrice;
        target.PlayerValueIndex = row.PlayerValueIndex;
        target.ExpectedPoints = row.ExpectedPoints;
        target.TeamImportanceScore = row.TeamImportanceScore;
        target.ConsistencyScore = row.ConsistencyScore;
        target.RecentFormScore = row.RecentFormScore;
        target.MinutesProbability = row.MinutesProbability;
        target.PositionScarcityScore = row.PositionScarcityScore;
        target.FormRating = row.FormRating;
        target.InsufficientData = row.InsufficientData;
        target.PriceLocked = true;
        target.ValuationVersion = version;
        target.LastValuationDate = now;
    }

    private async Task<ValuationEngineReport> RunAsync(int seasonId, CancellationToken ct)
    {
        var season = await db.Seasons.FirstOrDefaultAsync(s => s.Id == seasonId, ct)
            ?? throw new NotFoundException($"Season {seasonId} doesn't exist.");

        var now = time.GetUtcNow();

        // Use current season finished fixtures first; fall back to prior season in the same competition
        // only if the target season has fewer than 16 finished fixtures (pre-season).
        var targetFixtures = await db.Fixtures
            .Where(f => f.SeasonId == seasonId && !f.IsPlaceholder)
            .ToListAsync(ct);

        var finishedTarget = targetFixtures
            .Where(f => MatchFactsDecoder.Counts(f.StateId) && MatchStatusExtensions.IsFinal(f.StateId))
            .ToList();

        var scoredFixtures = finishedTarget;
        if (finishedTarget.Count < 16)
        {
            var priorSeasons = await db.Seasons
                .Where(s => s.CompetitionId == season.CompetitionId && s.Id != seasonId)
                .OrderByDescending(s => s.StartingAt ?? DateOnly.MinValue)
                .ThenByDescending(s => s.Id)
                .Select(s => s.Id)
                .ToListAsync(ct);

            foreach (var priorId in priorSeasons)
            {
                var priorFixtures = (await db.Fixtures
                    .Where(f => f.SeasonId == priorId && !f.IsPlaceholder)
                    .ToListAsync(ct))
                    .Where(f => MatchFactsDecoder.Counts(f.StateId) && MatchStatusExtensions.IsFinal(f.StateId))
                    .ToList();
                if (priorFixtures.Count > 0)
                {
                    scoredFixtures = finishedTarget.Concat(priorFixtures).ToList();
                    break;
                }
            }
        }

        var fixtureDates = scoredFixtures.ToDictionary(f => f.Id, f => f.StartingAt ?? DateTimeOffset.MinValue);
        var allFacts = await facts.LoadAsync(scoredFixtures, now, ct);
        var factsByPlayer = allFacts.GroupBy(f => f.PlayerId).ToDictionary(g => g.Key, g => g.ToList());

        // Optional rich per-player stats once sync V052 (football.player_fixture_stats) exists
        var richStats = await LoadRichFixtureStatsAsync(scoredFixtures.Select(f => f.Id).ToList(), ct);

        // Count observed finished fixtures per club
        var clubMatchesObserved = scoredFixtures
            .SelectMany(f => new[] { f.HomeTeamId, f.AwayTeamId }.Where(t => t is not null).Select(t => t!.Value))
            .GroupBy(t => t)
            .ToDictionary(g => g.Key, g => g.Count());

        var players = await db.Players.ToListAsync(ct);
        var clubs = await football.GetLatestClubsAsync(seasonId, ct);
        var teams = await db.Teams.ToDictionaryAsync(t => t.Id, t => t.Name, ct);
        var available = await availability.GetAsync(seasonId, ct);

        var overrides = (await db.PriceOverrides.Where(o => o.SeasonId == seasonId).ToListAsync(ct))
            .GroupBy(o => o.PlayerId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).First());

        var inputs = players
            .Select(p =>
            {
                var pos = PositionExtensions.FromSportmonks(p.PositionId);
                if (pos == Position.Unknown) return null;

                int? clubId = clubs.TryGetValue(p.SportmonksPlayerId, out var cid) ? cid : null;
                var clubName = clubId is { } c && teams.TryGetValue(c, out var tn) ? tn : null;
                var isAvailable = available.IsAvailable(p.Id, p.SportmonksPlayerId);

                // Restrict pricing to players active in the current season (have a current club or admin availability override).
                if (!isAvailable && clubId is null)
                {
                    return null;
                }

                factsByPlayer.TryGetValue(p.Id, out var playerFixtures);
                var matchStats = (playerFixtures ?? [])
                    .Select(pf =>
                    {
                        var f = pf.Facts;
                        var key = (f.FixtureId, p.SportmonksPlayerId);
                        richStats.TryGetValue(key, out var det);

                        var mins = det is not null && det.TryGetValue(StatTypes.MinutesPlayed, out var mp) && mp > 0
                            ? (int)mp
                            : PlayerScoring.Minutes(f);

                        return new ValuationMatchStat
                        {
                            MatchDateUtc = fixtureDates.GetValueOrDefault(f.FixtureId, DateTimeOffset.MinValue),
                            Started = f.Started,
                            Minutes = mins,
                            Goals = f.Goals,
                            Assists = det is not null && det.TryGetValue(StatTypes.Assists, out var ast) && ast > f.Assists ? (int)ast : f.Assists,
                            ShotsOnTarget = det is not null ? (int)det.GetValueOrDefault(StatTypes.ShotsOnTarget) : 0,
                            ShotsOffTarget = det is not null ? (int)det.GetValueOrDefault(StatTypes.ShotsOffTarget) : 0,
                            ShotsBlocked = det is not null ? (int)det.GetValueOrDefault(StatTypes.ShotsBlocked) : 0,
                            KeyPasses = det is not null ? (int)det.GetValueOrDefault(StatTypes.KeyPasses) : 0,
                            BigChancesCreated = det is not null ? (int)det.GetValueOrDefault(StatTypes.BigChancesCreated) : 0,
                            SuccessfulDribbles = det is not null ? (int)det.GetValueOrDefault(StatTypes.SuccessfulDribbles) : 0,
                            Tackles = det is not null ? (int)det.GetValueOrDefault(StatTypes.Tackles) : 0,
                            Interceptions = det is not null ? (int)det.GetValueOrDefault(StatTypes.Interceptions) : 0,
                            Clearances = det is not null ? (int)det.GetValueOrDefault(StatTypes.Clearances) : 0,
                            AerialDuelsWon = det is not null ? (int)det.GetValueOrDefault(StatTypes.AerialsWon) : 0,
                            BallRecoveries = det is not null ? (int)det.GetValueOrDefault(StatTypes.BallRecovery) : 0,
                            CleanSheet = (f.GoalsConceded ?? 1) == 0 && mins >= _rules.CleanSheetMinMinutes,
                            Saves = det is not null ? (int)det.GetValueOrDefault(StatTypes.Saves) : 0,
                            YellowCards = f.YellowCards,
                            RedCards = f.RedCard || f.SecondYellow ? 1 : 0,
                            OwnGoals = f.OwnGoals,
                        };
                    })
                    .ToList();

                var observedForClub = clubId is { } c2 ? clubMatchesObserved.GetValueOrDefault(c2, 0) : 0;
                var overridePrice = overrides.TryGetValue(p.Id, out var ov) ? ov.Price : null;

                return new ValuationPlayerInput(
                    PlayerId: p.Id,
                    Name: FootballService.NameOf(p),
                    Position: pos,
                    ClubId: clubId,
                    ClubName: clubName,
                    Available: isAvailable,
                    ClubMatchesObserved: observedForClub,
                    Matches: matchStats,
                    AdminOverridePrice: overridePrice);
            })
            .Where(x => x is not null)
            .Select(x => x!)
            .ToList();

        return _engine.Evaluate(inputs, now);
    }

    private async Task<Dictionary<(int FixtureId, long SportmonksPlayerId), Dictionary<short, decimal>>> LoadRichFixtureStatsAsync(
        IReadOnlyList<int> fixtureIds, CancellationToken ct)
    {
        var result = new Dictionary<(int FixtureId, long SportmonksPlayerId), Dictionary<short, decimal>>();
        if (fixtureIds.Count == 0 || !await schema.HasTableAsync("football", "player_fixture_stats", ct))
        {
            return result;
        }

        var conn = db.Database.GetDbConnection();
        var shouldClose = conn.State != System.Data.ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT fixture_id, sportmonks_player_id, type_id, COALESCE(value, 0)
                FROM football.player_fixture_stats
                WHERE withdrawn_at IS NULL AND fixture_id = ANY(@fixtures)
                """;
            AddParam(cmd, "fixtures", fixtureIds.ToArray());

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (reader.IsDBNull(1)) continue;
                var fxId = reader.GetInt32(0);
                var smPlayerId = reader.GetInt64(1);
                var typeId = reader.GetInt16(2);
                var val = reader.GetDecimal(3);

                var key = (fxId, smPlayerId);
                if (!result.TryGetValue(key, out var map))
                {
                    map = [];
                    result[key] = map;
                }
                map[typeId] = val;
            }
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }

        return result;
    }

    private static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
