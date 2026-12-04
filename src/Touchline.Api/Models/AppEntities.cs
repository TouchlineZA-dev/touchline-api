namespace Touchline.Api.Models;

// Models for the `app` schema, which this API owns (read + write).
// Columns follow the existing app tables plus docs/migrations 002 and 003.
// No DELETE is granted on `app` — use flags (e.g. IsActive) instead of deleting.
// Schema changes go through Flyway in the sync repo, not ad hoc DDL.

public class AppUser
{
    public int Id { get; set; }
    /// <summary>Optional since docs/migrations/009 (Apple relay, phone, Facebook without email). The Supabase subject is the key.</summary>
    public string? Email { get; set; }
    public string Username { get; set; } = "";
    /// <summary>Required by V014. docs/migrations/002 makes it nullable (Supabase Auth holds credentials).</summary>
    public string? PasswordHash { get; set; }
    /// <summary>Supabase Auth user id (JWT "sub"). Requires docs/migrations/002.</summary>
    public Guid? AuthUserId { get; set; }
    public bool IsActive { get; set; } = true;
    // app.users.is_admin (docs/migrations/003) is deliberately not mapped: inserting users through
    // /me must keep working before 003. AdminService reads it with its own query.
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class Gameweek
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }
    public bool IsActive { get; set; }
    /// <summary>Nullable until existing rows are backfilled (V031).</summary>
    public int? SeasonId { get; set; }
    /// <summary>Squad changes lock at this time (UTC). docs/migrations/003.</summary>
    public DateTimeOffset? DeadlineAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class FantasyTeam
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public int SeasonId { get; set; }
    public string Name { get; set; } = "";
    /// <summary>
    /// Millions of rand. Required, so every new team states its budget: always set it from
    /// FantasyRules.Budget (Fantasy:Budget), the one source of truth. No default here on purpose.
    /// </summary>
    public required decimal BudgetRemaining { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// app.fantasy_squads — one row per picked player per team per gameweek.
/// DB enforces (V031): a player once per team per gameweek; at most one captain
/// and one vice-captain per team per gameweek.
/// </summary>
public class FantasySquadPick
{
    public int Id { get; set; }
    public int FantasyTeamId { get; set; }
    /// <summary>Internal football.players.id.</summary>
    public int PlayerId { get; set; }
    public int GameweekId { get; set; }
    public bool IsCaptain { get; set; }
    public bool IsViceCaptain { get; set; }
    public bool IsOnBench { get; set; }
    /// <summary>1–4 for bench players, null for starters. docs/migrations/003.</summary>
    public short? BenchOrder { get; set; }
    public decimal? PurchasePrice { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class PointsResult
{
    public int Id { get; set; }
    public int FantasyTeamId { get; set; }
    public int PlayerId { get; set; }
    public int GameweekId { get; set; }
    public int Points { get; set; }
    /// <summary>JSON with the per-event points math.</summary>
    public string? Breakdown { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class LeaderboardEntry
{
    public int Id { get; set; }
    public int GameweekId { get; set; }
    public int UserId { get; set; }
    public int FantasyTeamId { get; set; }
    public int TotalPoints { get; set; }
    public int? Rank { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public class PlayerPrice
{
    public int Id { get; set; }
    public int PlayerId { get; set; }
    public int SeasonId { get; set; }
    /// <summary>Millions of rand. docs/migrations/003 sets the column default to 4.0.</summary>
    public decimal Price { get; set; } = 4.0m;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Append-only price history. Insert a new row per change; never update.</summary>
public class PlayerPriceChange
{
    public int Id { get; set; }
    public int PlayerId { get; set; }
    public int SeasonId { get; set; }
    public int GameweekId { get; set; }
    public decimal OldPrice { get; set; }
    public decimal NewPrice { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>app.player_valuations: full TouchlineZA PVI breakdown and static lock state (migration 013).</summary>
public class PlayerValuationRecord
{
    public int Id { get; set; }
    public int PlayerId { get; set; }
    public int SeasonId { get; set; }
    public decimal FantasyPrice { get; set; }
    public decimal BasePrice { get; set; }
    public decimal PlayerValueIndex { get; set; }
    public decimal ExpectedPoints { get; set; }
    public decimal TeamImportanceScore { get; set; }
    public decimal ConsistencyScore { get; set; }
    public decimal RecentFormScore { get; set; }
    public decimal MinutesProbability { get; set; }
    public decimal PositionScarcityScore { get; set; }
    public decimal? FormRating { get; set; }
    public bool InsufficientData { get; set; }
    public bool PriceLocked { get; set; }
    public string ValuationVersion { get; set; } = "";
    public DateTimeOffset LastValuationDate { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
