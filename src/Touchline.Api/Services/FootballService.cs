using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Touchline.Api.Business;
using Touchline.Api.Data;
using Touchline.Api.Fantasy;
using Touchline.Api.Models;

namespace Touchline.Api.Services;

public sealed class FootballService(
    TouchlineDbContext db, IOptions<FootballOptions> options, IOptions<FantasyRules> fantasy, AvailabilityService availability, FootballReads reads)
{
    /// <summary>
    /// Price when app.player_prices has no row: the position's minimum price (Fantasy:Pricing),
    /// the same price a player with no history gets. Replaces the old 50.0 default, which can't
    /// work with a R300.0m budget.
    /// </summary>
    public decimal DefaultPrice(Position position) =>
        Math.Max(fantasy.Value.Pricing.MinimumPlayerPrice,
            position == Position.Unknown ? fantasy.Value.Pricing.Goalkeeper.Min : fantasy.Value.Pricing.RangeFor(position).Min);

    public Task<SeasonSummary?> GetCurrentPslSeasonAsync(CancellationToken ct = default)
    {
        var pslId = options.Value.PslSportmonksCompetitionId;

        return (from c in db.Competitions
                join s in db.Seasons on c.Id equals s.CompetitionId
                where c.SportmonksCompetitionId == pslId && s.IsCurrent
                select new SeasonSummary(s.Id, s.Name, s.CompetitionId, s.StartingAt, s.EndingAt))
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Clubs in a season: teams that play at least one of its fixtures. football.teams also holds
    /// clubs from other leagues the sync has seen (311 rows on 2026-11-22), so it isn't filtered by itself.
    /// </summary>
    public async Task<IReadOnlyList<TeamSummary>> GetTeamsAsync(int seasonId, CancellationToken ct = default)
    {
        var seasonFixtures = db.Fixtures.Where(f => f.SeasonId == seasonId && !f.IsPlaceholder);
        var teams = await db.Teams
            .Where(t => !t.IsPlaceholder
                && seasonFixtures.Any(f => f.HomeTeamId == t.Id || f.AwayTeamId == t.Id))
            .OrderBy(t => t.Name)
            .ToListAsync(ct);

        return teams.Select(t => new TeamSummary(t.Id, t.Name, t.ShortCode, RealImageOrNull(t.ImagePath))).ToList();
    }

    /// <summary>GET /clubs: the season's clubs with internal and Sportmonks ids.</summary>
    public async Task<IReadOnlyList<ClubView>> GetClubsAsync(int seasonId, CancellationToken ct = default)
    {
        var seasonFixtures = db.Fixtures.Where(f => f.SeasonId == seasonId && !f.IsPlaceholder);
        var teams = await db.Teams
            .Where(t => !t.IsPlaceholder && seasonFixtures.Any(f => f.HomeTeamId == t.Id || f.AwayTeamId == t.Id))
            .OrderBy(t => t.Name)
            .ToListAsync(ct);
        return teams.Select(t => new ClubView(t.Id, t.SportmonksTeamId, t.Name, t.ShortCode, RealImageOrNull(t.ImagePath))).ToList();
    }

    public async Task<IReadOnlyList<PlayerSummary>> GetPlayersAsync(int seasonId, CancellationToken ct = default)
    {
        var players = await db.Players.ToListAsync(ct);

        var prices = await db.PlayerPrices
            .Where(p => p.SeasonId == seasonId)
            .ToDictionaryAsync(p => p.PlayerId, p => p.Price, ct);

        var teams = await db.Teams.ToDictionaryAsync(t => t.Id, ct);

        var clubBySportmonksId = await GetLatestClubsAsync(seasonId, ct);
        var available = await availability.GetAsync(seasonId, ct);

        return players
            .Select(p =>
            {
                var position = PositionExtensions.FromSportmonks(p.PositionId);
                Team? team = null;
                if (clubBySportmonksId.TryGetValue(p.SportmonksPlayerId, out var teamId))
                {
                    teams.TryGetValue(teamId, out team);
                }

                return new PlayerSummary(
                    Id: p.Id,
                    SportmonksPlayerId: p.SportmonksPlayerId,
                    Name: PlayerName(p),
                    Position: position,
                    TeamId: team?.Id,
                    Team: team?.Name,
                    TeamCrest: RealImageOrNull(team?.ImagePath),
                    NationalityId: p.NationalityId,
                    ImageUrl: RealImageOrNull(p.ImagePath),
                    Price: prices.TryGetValue(p.Id, out var price) ? price : DefaultPrice(position),
                    Available: position != Position.Unknown && available.IsAvailable(p.Id, p.SportmonksPlayerId));
            })
            .OrderBy(p => p.Name)
            .ToList();
    }

    /// <summary>
    /// football.players has no club column, so a player's club is the team he most recently lined
    /// up for this season (same approach as the Netlify players function). Keyed by Sportmonks id;
    /// see the ID-space rule.
    /// </summary>
    public async Task<Dictionary<long, int>> GetLatestClubsAsync(int seasonId, CancellationToken ct = default)
    {
        // Withdrawn lineup rows (touchline-sync V041) don't count; before V041 there are none.
        var clubs = await (await reads.LineupsHaveWithdrawnAsync(ct)
            ? db.Database.SqlQuery<PlayerClubRow>($"""
                SELECT DISTINCT ON (l.sportmonks_player_id)
                       l.sportmonks_player_id AS "SportmonksPlayerId",
                       l.team_id              AS "TeamId"
                FROM football.player_lineups l
                JOIN football.fixtures f ON f.id = l.fixture_id
                WHERE f.season_id = {seasonId}
                  AND l.sportmonks_player_id IS NOT NULL
                  AND l.team_id IS NOT NULL
                  AND l.withdrawn_at IS NULL
                ORDER BY l.sportmonks_player_id, f.starting_at DESC NULLS LAST
                """)
            : db.Database.SqlQuery<PlayerClubRow>($"""
                SELECT DISTINCT ON (l.sportmonks_player_id)
                       l.sportmonks_player_id AS "SportmonksPlayerId",
                       l.team_id              AS "TeamId"
                FROM football.player_lineups l
                JOIN football.fixtures f ON f.id = l.fixture_id
                WHERE f.season_id = {seasonId}
                  AND l.sportmonks_player_id IS NOT NULL
                  AND l.team_id IS NOT NULL
                ORDER BY l.sportmonks_player_id, f.starting_at DESC NULLS LAST
                """)).ToListAsync(ct);

        return clubs.ToDictionary(c => c.SportmonksPlayerId, c => c.TeamId);
    }

    /// <summary>Display name: display_name, then common_name, then first + last.</summary>
    public static string NameOf(Player p) => PlayerName(p);

    /// <summary>Null for Sportmonks' stock "placeholder" image.</summary>
    public static string? ImageOrNull(string? url) => RealImageOrNull(url);

    /// <summary>The current season of a competition (internal football.competitions.id).</summary>
    public Task<SeasonSummary?> GetCurrentSeasonAsync(int competitionId, CancellationToken ct = default) =>
        db.Seasons.Where(s => s.CompetitionId == competitionId && s.IsCurrent)
            .Select(s => new SeasonSummary(s.Id, s.Name, s.CompetitionId, s.StartingAt, s.EndingAt))
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// Fixtures of a season, optionally between two instants and/or for one club. Status and phase come
    /// from MatchStateMatrix; a match that hasn't started has a null score.
    /// </summary>
    public async Task<IReadOnlyList<FixtureSummary>> GetFixturesAsync(
        int seasonId, DateTimeOffset? from, DateTimeOffset? to, CancellationToken ct = default, int? teamId = null)
    {
        var query = db.Fixtures.Where(f => f.SeasonId == seasonId);
        if (teamId is not null)
        {
            query = query.Where(f => f.HomeTeamId == teamId || f.AwayTeamId == teamId);
        }

        // Npgsql only writes UTC DateTimeOffset values to timestamptz.
        if (from is not null)
        {
            var fromUtc = from.Value.ToUniversalTime();
            query = query.Where(f => f.StartingAt >= fromUtc);
        }
        if (to is not null)
        {
            var toUtc = to.Value.ToUniversalTime();
            query = query.Where(f => f.StartingAt <= toUtc);
        }

        var fixtures = await query.OrderBy(f => f.StartingAt).ToListAsync(ct);
        var teamNames = await db.Teams.ToDictionaryAsync(t => t.Id, t => t.Name, ct);

        string NameOf(int? id) => id is not null && teamNames.TryGetValue(id.Value, out var n) ? n : "TBD";

        return fixtures
            .Select(f =>
            {
                var state = MatchStateMatrix.For(f.StateId);
                var showScore = state.Played || state.ResultFinal;
                return new FixtureSummary(
                    f.Id,
                    f.SportmonksFixtureId,
                    f.StartingAt,
                    state.Status,
                    f.StateId,
                    f.HomeTeamId,
                    NameOf(f.HomeTeamId),
                    f.AwayTeamId,
                    NameOf(f.AwayTeamId),
                    showScore ? f.HomeScore ?? 0 : null,
                    showScore ? f.AwayScore ?? 0 : null,
                    state.Phase,
                    state.NeedsReview,
                    f.CompetitionId);
            })
            .ToList();
    }

    /// <summary>display_name, then common_name, then first + last (Netlify players function order).</summary>
    private static string PlayerName(Player p)
    {
        if (!string.IsNullOrWhiteSpace(p.DisplayName)) return p.DisplayName;
        if (!string.IsNullOrWhiteSpace(p.CommonName)) return p.CommonName;

        var full = string.Join(' ', new[] { p.Firstname, p.Lastname }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return full.Length > 0 ? full : "Unknown player";
    }

    /// <summary>Sportmonks returns a stock "placeholder" URL when there is no image (BACKEND_INTEGRATION.md §12).</summary>
    private static string? RealImageOrNull(string? url) =>
        string.IsNullOrWhiteSpace(url) || url.Contains("placeholder", StringComparison.OrdinalIgnoreCase) ? null : url;
}

/// <summary>Row shape for the latest-club raw SQL query. Property names match the quoted column aliases.</summary>
internal sealed class PlayerClubRow
{
    public long SportmonksPlayerId { get; set; }
    public int TeamId { get; set; }
}
