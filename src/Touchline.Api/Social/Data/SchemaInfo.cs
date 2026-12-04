namespace Touchline.Api.Social.Data;

/// <summary>
/// Which optional tables and columns are live, read once from information_schema and cached. information_schema
/// lists only objects the connecting role has a privilege on, so a column that exists but isn't granted to
/// social_api_user counts as missing, which is exactly when selecting it would fail. Code checks this before
/// using anything a later migration adds, so it never crashes on a column that isn't live yet (CLAUDE.md).
/// The cache is refreshed after <see cref="RefreshAfter"/> so a migration applied while the service runs is
/// picked up without a restart. If the database can't be reached, nothing is cached and the error surfaces.
/// </summary>
public sealed class SchemaInfo(Db db, TimeProvider time)
{
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Snapshot? _snapshot;

    private sealed record Snapshot(HashSet<string> Tables, HashSet<string> Columns, DateTimeOffset LoadedAt);

    public async Task<bool> HasColumnAsync(string schema, string table, string column, CancellationToken ct = default) =>
        (await LoadAsync(ct)).Columns.Contains($"{schema}.{table}.{column}");

    public async Task<bool> HasTableAsync(string schema, string table, CancellationToken ct = default) =>
        (await LoadAsync(ct)).Tables.Contains($"{schema}.{table}");

    /// <summary>
    /// Migration 003 (hardening) is live: signed resolutions, the verifier's tables. Until it is, resolution refuses to
    /// run (503 schema_not_ready), the verifier idles and responses carry verified = null.
    /// </summary>
    public async Task<bool> HardeningAsync(CancellationToken ct = default) =>
        await HasTableAsync("social", "call_resolutions", ct) && await HasTableAsync("social", "chain_verification", ct)
        && await HasTableAsync("social", "integrity_failures", ct) && await HasColumnAsync("social", "calls", "verification_failed_at", ct);

    /// <summary>
    /// Migration 022 (Fan Zone) is live: author removals, private-room management, blocks, reply markers and Match
    /// Insight. Until it is, those routes answer 503 schema_not_ready and reads behave as before (nothing is removed or
    /// blocked).
    /// </summary>
    public async Task<bool> FanZoneAsync(CancellationToken ct = default) =>
        await HasTableAsync("social", "author_removals", ct) && await HasTableAsync("social", "room_events", ct)
        && await HasTableAsync("social", "room_members_current", ct) && await HasTableAsync("social", "blocks_current", ct)
        && await HasTableAsync("social", "reply_seen", ct) && await HasTableAsync("social", "match_picks", ct)
        && await HasTableAsync("social", "pick_snapshots", ct) && await HasColumnAsync("social", "rooms", "closed_at", ct);

    /// <summary>
    /// Migration 023: the half-time switch, Man of the Match and Man of the Weekend (on top of 022). Until it is live
    /// those routes answer 503 schema_not_ready and insight has no half-time section.
    /// </summary>
    public async Task<bool> HalftimeAwardsAsync(CancellationToken ct = default) =>
        await FanZoneAsync(ct) && await HasTableAsync("social", "match_moments", ct) && await HasTableAsync("social", "pick_switches", ct)
        && await HasTableAsync("social", "halftime_snapshots", ct) && await HasTableAsync("social", "motm_votes", ct)
        && await HasTableAsync("social", "motm_results", ct) && await HasTableAsync("social", "motw_votes", ct)
        && await HasTableAsync("social", "motw_results", ct) && await HasTableAsync("football", "player_lineups", ct);

    /// <summary>The gameweek tables Man of the Weekend reads (app.gameweeks and the fixture assignments, V043).</summary>
    public async Task<bool> GameweeksAsync(CancellationToken ct = default) =>
        await HasTableAsync("app", "gameweeks", ct) && await HasTableAsync("app", "fixture_gameweek_assignments", ct);

    /// <summary>Forget the cache (tests, or after a known migration).</summary>
    public void Reset() => _snapshot = null;

    private async Task<Snapshot> LoadAsync(CancellationToken ct)
    {
        var current = _snapshot;
        if (current is not null && time.GetUtcNow() - current.LoadedAt < RefreshAfter) return current;
        await _gate.WaitAsync(ct);
        try
        {
            current = _snapshot;
            if (current is not null && time.GetUtcNow() - current.LoadedAt < RefreshAfter) return current;
            var tables = await db.QueryAsync("""
                SELECT table_schema || '.' || table_name AS name FROM information_schema.tables
                WHERE table_schema IN ('app', 'football', 'social')
                """, null, r => r.GetString(0), ct);
            var columns = await db.QueryAsync("""
                SELECT table_schema || '.' || table_name || '.' || column_name AS name FROM information_schema.columns
                WHERE table_schema IN ('app', 'football', 'social')
                """, null, r => r.GetString(0), ct);
            _snapshot = new Snapshot(tables.ToHashSet(StringComparer.Ordinal), columns.ToHashSet(StringComparer.Ordinal), time.GetUtcNow());
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }
}
