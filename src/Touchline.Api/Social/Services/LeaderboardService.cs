using Microsoft.Extensions.Options;
using Touchline.Api.Social.Data;
using Touchline.Social.Core;
using Touchline.Social.Core.Reputation;

namespace Touchline.Api.Social.Services;

public sealed record LeaderboardRow(int Rank, int UserId, string Username, decimal Score, int Won, int Lost, int Void, decimal? Accuracy, string Tier);

public sealed record PeriodRecord(decimal Score, int Won, int Lost, int Void, decimal? Accuracy, string Tier);

public sealed record ReputationView(int UserId, string Username, PeriodRecord Season, PeriodRecord Week, PeriodRecord AllTime);

/// <summary>
/// The Call Score leaderboard and reputation (Core ReputationRules). Scores are summed from resolved Calls:
/// season = Calls on fixtures of the current season (football.seasons.is_current); week = Calls resolved in the last
/// 7 days. Deleted accounts are left out.
/// </summary>
public sealed class LeaderboardService(Db db, SchemaInfo schema, IOptions<SocialRules> rules)
{
    public const string Season = "season";
    public const string Week = "week";

    private static string PeriodFilter(string period) => period switch
    {
        Season => "EXISTS (SELECT 1 FROM football.fixtures f JOIN football.seasons s ON s.id = f.season_id WHERE f.id = c.fixture_id AND s.is_current)",
        Week => "c.resolved_at >= now() - interval '7 days'",
        _ => "true",
    };

    public async Task<Paged<LeaderboardRow>> LeaderboardAsync(string? period, int? clubId, int? page, int? pageSize, CancellationToken ct)
    {
        var p = (period ?? Season).ToLowerInvariant();
        if (p is not (Season or Week)) throw ApiProblem.BadRequest("invalid_request", "period must be 'season' or 'week'.");
        if (clubId is not null && !await schema.HasColumnAsync("app", "users", "favourite_club_id", ct))
        {
            throw ApiProblem.Unavailable("schema_not_ready", "The club filter needs app.users.favourite_club_id, which isn't live yet.");
        }
        var deleted = await schema.HasColumnAsync("app", "users", "deleted_at", ct) ? "AND u.deleted_at IS NULL" : "";
        var club = clubId is null ? "" : "AND u.favourite_club_id = @clubId";
        var signed = await SignedFilterAsync(ct);
        var (pageNo, size, offset, fetch) = Paging.Of(page, pageSize);
        var rows = await db.QueryAsync($"""
            WITH totals AS (
                SELECT c.author_id, sum(c.points) AS score,
                       count(*) FILTER (WHERE c.status = 'won')::int AS won,
                       count(*) FILTER (WHERE c.status = 'lost')::int AS lost,
                       count(*) FILTER (WHERE c.status = 'void')::int AS void
                FROM social.calls c
                WHERE c.status <> 'open' AND {PeriodFilter(p)} {signed}
                GROUP BY c.author_id
            )
            SELECT rank() OVER (ORDER BY t.score DESC)::int AS rank, t.author_id, u.username, t.score, t.won, t.lost, t.void
            FROM totals t JOIN app.users u ON u.id = t.author_id
            WHERE true {deleted} {club}
            ORDER BY t.score DESC, t.won DESC, t.author_id
            LIMIT @fetch OFFSET @offset
            """, new { clubId, fetch, offset }, r => Row(r.Get<int>("rank"), r.Get<int>("author_id"), r.Get<string>("username"),
                r.Get<decimal>("score"), r.Get<int>("won"), r.Get<int>("lost"), r.Get<int>("void")), ct);
        return Paging.Make(rows, pageNo, size);
    }

    public async Task<ReputationView> ReputationAsync(int userId, CancellationToken ct)
    {
        var username = await db.ScalarAsync<string>("SELECT username FROM app.users WHERE id = @userId", new { userId }, ct)
            ?? throw ApiProblem.NotFound("user_not_found", "There's no user with that id.");
        return new ReputationView(userId, username, await PeriodAsync(userId, Season, ct), await PeriodAsync(userId, Week, ct), await PeriodAsync(userId, "all", ct));
    }

    private async Task<PeriodRecord> PeriodAsync(int userId, string period, CancellationToken ct)
    {
        var row = await db.SingleAsync($"""
            SELECT COALESCE(sum(c.points), 0) AS score,
                   count(*) FILTER (WHERE c.status = 'won')::int AS won,
                   count(*) FILTER (WHERE c.status = 'lost')::int AS lost,
                   count(*) FILTER (WHERE c.status = 'void')::int AS void
            FROM social.calls c WHERE c.author_id = @userId AND c.status <> 'open' AND {PeriodFilter(period)} {await SignedFilterAsync(ct)}
            """, new { userId }, r => (Score: r.Get<decimal>("score"), Won: r.Get<int>("won"), Lost: r.Get<int>("lost"), Void: r.Get<int>("void")), ct);
        var record = new CallRecord(row.Won, row.Lost, row.Void, row.Score);
        return new PeriodRecord(row.Score, row.Won, row.Lost, row.Void, ReputationRules.Accuracy(record, rules.Value), TierName(ReputationRules.TierFor(record, rules.Value)));
    }

    private LeaderboardRow Row(int rank, int userId, string username, decimal score, int won, int lost, int @void)
    {
        var record = new CallRecord(won, lost, @void, score);
        return new LeaderboardRow(rank, userId, username, score, won, lost, @void, ReputationRules.Accuracy(record, rules.Value),
            TierName(ReputationRules.TierFor(record, rules.Value)));
    }

    /// <summary>
    /// With migration 003, only Calls resolved with a signed call_resolution record that the verifier hasn't flagged count
    /// (review M3): a status or points written straight into the database don't reach the leaderboard.
    /// </summary>
    private async Task<string> SignedFilterAsync(CancellationToken ct) => await schema.HardeningAsync(ct)
        ? "AND EXISTS (SELECT 1 FROM social.call_resolutions cr WHERE cr.id = c.resolution_id AND cr.call_id = c.id AND cr.status = c.status AND cr.points = c.points) " +
          "AND NOT EXISTS (SELECT 1 FROM social.integrity_failures f WHERE f.record_type = 'call_resolution' AND f.record_id = c.resolution_id)"
        : "";

    public static string TierName(Tier tier) => tier.ToString().ToLowerInvariant();
}
