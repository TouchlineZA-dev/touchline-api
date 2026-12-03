using Npgsql;
using Touchline.Social.Core;

namespace Touchline.Api.Social;

/// <summary>
/// The social module's switch and module-wide settings ("Social" section; docs/social/README.md). The module is OFF
/// unless Social:Enabled is true: no social routes, no /hubs/live, no social workers and no social database connection.
/// The game rules in the same section (BasePoints, EditWindowMinutes, ...) bind to <see cref="SocialRules"/>.
/// </summary>
public sealed class SocialOptions
{
    public const string SectionName = "Social";

    /// <summary>Turns the social module on. Default false.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The service is only reachable through a reverse proxy (Railway): for social routes and the hub, take the client
    /// IP from the last X-Forwarded-For hop the proxy added, so per-IP social rate limits apply per client and not to the
    /// proxy as a whole (social review 2026-11-28, M6). Leave false when clients can reach the app directly, or they could
    /// spoof their IP. Never changes how the rest of the API sees the client IP.
    /// </summary>
    public bool BehindProxy { get; set; }

    public static bool IsEnabled(IConfiguration config) => config.GetValue<bool>($"{SectionName}:Enabled");
}

/// <summary>
/// Refuses incomplete or unsafe social configuration at startup (adapted from Operations.cs StartupValidation). Runs only
/// when the module is on. Messages name the setting, never its value.
/// </summary>
public static class SocialStartupValidation
{
    public const string ApiRole = "social_api_user";

    /// <summary>The roles the social connection must never use: owners, the main API role and the worker.</summary>
    private static readonly string[] ForbiddenRoles = ["postgres", "supabase_admin", "app_api_user", "sync_worker_user"];

    public static IReadOnlyList<string> Problems(IConfiguration config, IHostEnvironment env)
    {
        var problems = new List<string>();
        var cs = config.GetConnectionString("Social");
        if (string.IsNullOrWhiteSpace(cs))
        {
            problems.Add("ConnectionStrings:Social is not set.");
        }
        else
        {
            try
            {
                var b = new NpgsqlConnectionStringBuilder(cs);
                if (b.SslMode is not (SslMode.Require or SslMode.VerifyCA or SslMode.VerifyFull)) problems.Add("ConnectionStrings:Social must use SSL Mode=Require (or stricter).");
                // The Supabase pooler user name is "<role>.<project-ref>".
                if (string.IsNullOrWhiteSpace(b.Username) || b.Username.Split('.')[0] != ApiRole)
                {
                    problems.Add($"ConnectionStrings:Social must connect as {ApiRole} (not an owner, app_api_user or the worker role).");
                }
            }
            catch (ArgumentException)
            {
                problems.Add("ConnectionStrings:Social can't be parsed.");
            }
        }

        var url = config["Supabase:Url"];
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var supabase) || supabase.Scheme != Uri.UriSchemeHttps)
        {
            problems.Add("Supabase:Url must be the environment's https Supabase project URL.");
        }
        var secret = config["Supabase:JwtSecret"];
        if (!string.IsNullOrEmpty(secret) && secret.Length < 32) problems.Add("Supabase:JwtSecret is too short (32+ characters) or should be empty when using signing keys.");

        // Blank entries (an empty Cors__AllowedOrigins__0) count as missing rather than crashing the check.
        var origins = (config.GetSection("Cors:AllowedOrigins").Get<string?[]>() ?? []).Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o!).ToArray();
        if (origins.Length == 0) problems.Add("Cors:AllowedOrigins must list the environment's web origins.");
        if (origins.Any(o => o.Contains('*') || !o.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
        {
            problems.Add("Cors:AllowedOrigins must be explicit https origins (no wildcards, no http).");
        }

        // Signing and encryption keys come only from configuration; throwaway keys are for Development and Testing only.
        var integrity = config.GetSection(Services.IntegrityOptions.SectionName).Get<Services.IntegrityOptions>() ?? new Services.IntegrityOptions();
        if (!integrity.SigningKeys.Any(k => !string.IsNullOrWhiteSpace(k.PrivateKeyPem)))
        {
            problems.Add("Social:Integrity:SigningKeys must include at least one key with a PrivateKeyPem (see docs/social/integrity.md).");
        }
        problems.AddRange(Services.IntegrityKeys.Problems(integrity));
        return problems;
    }

    /// <summary>
    /// The connection the social module must use: ConnectionStrings:Social, never the main API's. Throws (naming the
    /// setting, never the value) when it's missing, the same as the main API's ConnectionStrings:Touchline, or when it
    /// logs in as one of the roles the social module must never use.
    /// </summary>
    public static string RequireConnectionString(IConfiguration config)
    {
        var cs = config.GetConnectionString("Social");
        if (string.IsNullOrWhiteSpace(cs))
        {
            throw new InvalidOperationException(
                "Social:Enabled is true but ConnectionStrings:Social is not set. Locally add ConnectionStrings__Social to .env " +
                "(see .env.example); in hosting set the ConnectionStrings__Social environment variable. It logs in as " +
                ApiRole + ". Never commit it.");
        }
        string? user;
        try
        {
            user = new NpgsqlConnectionStringBuilder(cs).Username;
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("ConnectionStrings:Social can't be parsed.");
        }
        if (user is not null && ForbiddenRoles.Contains(user.Split('.')[0], StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"ConnectionStrings:Social must connect as {ApiRole}, not an owner, app_api_user or the worker role.");
        }
        return cs;
    }

    /// <summary>The Call Score base the migration 019 triggers check points against (social.expected_points).</summary>
    public const decimal MigrationBasePoints = 10m;

    /// <summary>The edit window the migration 019 trigger enforces on post revisions (social.check_revision_insert).</summary>
    public const int MigrationEditWindowMinutes = 15;

    /// <summary>
    /// SocialRules values the database also enforces: they must match migration 019 until a new migration changes the
    /// triggers. Messages name the setting and the required value (these aren't secrets).
    /// </summary>
    public static IReadOnlyList<string> RuleProblems(IConfiguration config)
    {
        var problems = new List<string>();
        var rules = new SocialRules();
        config.GetSection(SocialRules.SectionName).Bind(rules);
        if (rules.BasePoints != MigrationBasePoints)
        {
            problems.Add($"Social:BasePoints must be {MigrationBasePoints} (migration 019 checks Call points against it; changing it needs a new migration).");
        }
        if (rules.EditWindowMinutes != MigrationEditWindowMinutes)
        {
            problems.Add($"Social:EditWindowMinutes must be {MigrationEditWindowMinutes} (migration 019 enforces it on revisions; changing it needs a new migration).");
        }
        return problems;
    }

    /// <summary>
    /// Validates every environment except Development and Testing (social review L8: an environment named "Prod" or
    /// "Railway" used to skip the checks). Only called when Social:Enabled is true.
    /// </summary>
    public static void ThrowIfInvalid(IConfiguration config, IHostEnvironment env)
    {
        if (env.IsEnvironment("Testing")) return;
        // The database triggers from migration 019 hold their own copy of these numbers; refuse to run with
        // different ones, in every environment but Testing (Development included), or every write would be refused.
        var rules = RuleProblems(config);
        if (rules.Count > 0)
        {
            throw new InvalidOperationException($"Refusing to start in {env.EnvironmentName}: " + string.Join(" ", rules));
        }
        if (env.IsDevelopment()) return;
        var problems = Problems(config, env);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"Refusing to start in {env.EnvironmentName}: " + string.Join(" ", problems));
        }
    }
}
