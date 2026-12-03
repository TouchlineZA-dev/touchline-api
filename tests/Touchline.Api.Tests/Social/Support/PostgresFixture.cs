using Touchline.Api.Tests.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace Touchline.Api.Tests.Social.Support;

/// <summary>Database-backed test classes share one database and run one class at a time.</summary>
[CollectionDefinition(Name)]
public sealed class DbCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "social-postgres";
}

/// <summary>
/// One isolated database built from the pinned Touchline schema plus docs/migrations, the API connecting as
/// social_api_user with its real grants. Seeding runs as admin (the sync worker and touchline-api own those rows
/// in production). Tests use fresh ids, users and fixtures, so they're independent while sharing the database.
/// Never touches a shared or production database.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private static int _counter;
    private readonly List<SocialApiFactory> _factories = [];

    public string? SkipReason { get; private set; }
    public TestTokens Tokens { get; } = new();
    public TestDb Db { get; private set; } = null!;
    public SocialApiFactory Api { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var (server, skip) = await TestDatabase.ServerAsync();
        if (server is null)
        {
            SkipReason = skip;
            return;
        }
        Db = await TestDatabase.CreateAsync(server, "social");
        await SeedLanguagePolicyAsync();
        Api = CreateApi();
    }

    public Task DisposeAsync()
    {
        foreach (var f in _factories) f.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Another API instance on the same database, e.g. with a test clock or different settings.</summary>
    public SocialApiFactory CreateApi(TimeProvider? time = null, IReadOnlyDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? services = null)
    {
        var merged = new Dictionary<string, string?>(DefaultSettings);
        foreach (var (k, v) in settings ?? new Dictionary<string, string?>()) merged[k] = v;
        var factory = new SocialApiFactory(Db.ApiConnectionString, Tokens, time, merged, services, touchlineConnectionString: Db.TouchlineConnectionString);
        _factories.Add(factory);
        return factory;
    }

    // Placeholder terms and link rules for the language-policy tests, seeded into the test database the way
    // scripts/import-language-terms would load them. The real term list never appears in the repo or in tests.
    public const string BlockedTerm = "zzslurtest";        // hate: rejected with a strike
    public const string SwearTerm = "zzsweartest";         // swear: rejected, no strike
    public const string SexualTerm = "zzsexytest";         // swear, in a sex category: a strike inside a link
    public const string SoftenTerm = "zzheck";             // soften: replaced by SoftenReplacement
    public const string SoftenReplacement = "zzgosh";
    public const string NguniTerm = "isizzstem";           // hate, isiZulu: also matches after other noun prefixes
    public const string AllowedDomain = "example.co.za";   // allow, with subdomains
    public const string AllowedDomain2 = "footballsite.com";
    public const string BlockedDomain = "bad.footballsite.com";
    public const string AdultDomain = "zzadultsite.com";      // block, category adult: a strike

    private async Task SeedLanguagePolicyAsync()
    {
        static string N(string t) => Touchline.Social.Core.Moderation.WordFilter.Normalise(t);
        await Db.ExecAsync("""
            INSERT INTO social.language_terms (term, list, replacement, category, language) VALUES
                ($1, 'hate', NULL, 'slur', 'en'), ($2, 'swear', NULL, 'profanity', 'en'), ($3, 'swear', NULL, 'sex_test', 'en'),
                ($4, 'soften', $5, 'mild', 'en'), ($6, 'hate', NULL, 'slur', 'isiZulu')
            """, N(BlockedTerm), N(SwearTerm), N(SexualTerm), N(SoftenTerm), SoftenReplacement, N(NguniTerm));
        await Db.ExecAsync("""
            INSERT INTO social.link_rules (domain, rule, match, category) VALUES
                ($1, 'allow', 'domain', 'news'), ($2, 'allow', 'domain', 'football'), ($3, 'block', 'domain', 'scam'), ($4, 'block', 'domain', 'adult')
            """, AllowedDomain, AllowedDomain2, BlockedDomain, AdultDomain);
    }

    // One set of integrity keys for every test API instance in the run: records written through one instance must
    // verify in another (the resolution worker and the integrity verifier check every signature).
    private static readonly string TestSigningKey =
        System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKeyPem();
    private static readonly string TestEncryptionKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    private static readonly string TestLookupKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    public static readonly IReadOnlyDictionary<string, string?> DefaultSettings = new Dictionary<string, string?>
    {
        ["Social:Integrity:SigningKeys:0:Id"] = "test-k1",
        ["Social:Integrity:SigningKeys:0:PrivateKeyPem"] = TestSigningKey,
        ["Social:Integrity:EncryptionKeys:0:Id"] = "test-e1",
        ["Social:Integrity:EncryptionKeys:0:Key"] = TestEncryptionKey,
        ["Social:Integrity:LookupKey"] = TestLookupKey,
        // Tests run feed passes themselves, so the background pump never races them.
        ["Social:LiveFeed:Enabled"] = "false",
        ["Social:Resolution:Enabled"] = "false",
        ["Social:Checkpoint:Enabled"] = "false",
        ["Social:IntegrityVerifier:Enabled"] = "false",
        ["Social:HubSessions:Enabled"] = "false",
        // Verification tests call the verify routes many times in a row; the limit itself is tested in RateLimitTests.
        ["Social:RateLimits:VerificationsPerMinute"] = "10000",
    };

    public static int Next() => Interlocked.Increment(ref _counter) + Random.Shared.Next(1000, 9000) * 1000;

    public Task<T> ScalarAsync<T>(string sql, params object?[] args) => Db.ScalarAsync<T>(sql, args);

    public Task ExecAsync(string sql, params object?[] args) => Db.ExecAsync(sql, args);

    private TestUser? _visitor;

    /// <summary>
    /// A signed-in fan's token for reads that open system threads and public rooms (anonymous reads don't create
    /// them: review I5).
    /// </summary>
    public async Task<string> VisitorAsync() => (_visitor ??= await NewUserAsync()).Token;

    /// <summary>An app.users row as touchline-api would create it at sign-in.</summary>
    public async Task<TestUser> NewUserAsync(bool isAdmin = false, bool suspended = false, bool deleted = false,
        bool active = true, int? favouriteClubId = null, string? username = null)
    {
        var sub = Guid.NewGuid();
        var name = username ?? "fan_" + sub.ToString("N")[..12];
        var id = await Db.ScalarAsync<int>("""
            INSERT INTO app.users (email, username, auth_user_id, is_admin, is_active, suspended_at, deleted_at, favourite_club_id)
            VALUES ($1, $2, $3, $4, $5, CASE WHEN $6 THEN now() END, CASE WHEN $7 THEN now() END, $8)
            RETURNING id
            """, $"{name}@example.invalid", name, sub, isAdmin, active, suspended, deleted, favouriteClubId);
        return new TestUser(id, sub, name, Tokens.Create(sub, $"{name}@example.invalid"));
    }

    /// <summary>A season (current unless told otherwise) with a competition.</summary>
    public async Task<int> NewSeasonAsync(bool current = true)
    {
        var n = Next();
        var competition = await Db.ScalarAsync<int>(
            "INSERT INTO football.competitions (sportmonks_competition_id, name) VALUES ($1, 'Test league') RETURNING id", (long)n);
        if (current) await Db.ExecAsync("UPDATE football.seasons SET is_current = false WHERE is_current");
        return await Db.ScalarAsync<int>(
            "INSERT INTO football.seasons (sportmonks_season_id, competition_id, name, is_current) VALUES ($1, $2, '2026/2027', $3) RETURNING id",
            (long)n, competition, current);
    }

    public async Task<int> NewTeamAsync(string name)
    {
        return await Db.ScalarAsync<int>(
            "INSERT INTO football.teams (sportmonks_team_id, name) VALUES ($1, $2) RETURNING id", (long)Next(), name);
    }

    /// <summary>A fixture as the sync worker writes it.</summary>
    public async Task<TestFixture> NewFixtureAsync(DateTimeOffset? kickoff, short? state = 1, short? homeScore = null, short? awayScore = null,
        string home = "Chiefs", string away = "Pirates", int? seasonId = null)
    {
        var season = seasonId ?? await Db.ScalarAsync<int>("SELECT id FROM football.seasons WHERE is_current ORDER BY id DESC LIMIT 1");
        if (season == 0) season = await NewSeasonAsync();
        var competition = await Db.ScalarAsync<int>("SELECT competition_id FROM football.seasons WHERE id = $1", season);
        var homeId = await NewTeamAsync(home);
        var awayId = await NewTeamAsync(away);
        var id = await Db.ScalarAsync<int>("""
            INSERT INTO football.fixtures (sportmonks_fixture_id, competition_id, season_id, home_team_id, away_team_id, starting_at, state_id, home_score, away_score)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9) RETURNING id
            """, (long)Next(), competition, season, homeId, awayId, kickoff?.UtcDateTime, state, homeScore, awayScore);
        return new TestFixture(id, homeId, awayId, home, away);
    }
}

public sealed record TestUser(int Id, Guid Sub, string Username, string Token);

public sealed record TestFixture(int Id, int HomeTeamId, int AwayTeamId, string HomeName, string AwayName);
