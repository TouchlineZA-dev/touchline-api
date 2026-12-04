using System.Text.RegularExpressions;
using Npgsql;

namespace Touchline.Api.Tests.Db;

/// <summary>
/// The social migrations (docs/migrations 017–020, pending for touchline-sync) on top of the pinned Flyway schema and
/// this repo's pending API migrations, in that order: they apply cleanly, rerun safely, keep the main API role and the
/// social role apart, and pass the social SQL behaviour checks (tests/db/social/social_schema_test.sql, run as
/// social_api_user in one rolled-back transaction).
/// </summary>
public sealed class SocialSchemaTests
{
    private static async Task<string> ServerOrSkip()
    {
        var (server, skip) = await TestDatabase.ServerAsync();
        Skip.If(server is null, skip);
        return server!;
    }

    [Fact]
    public void Social_migrations_run_after_the_api_ones_in_order()
    {
        var versions = TestDatabase.Migrations().Select(m => m.Version).ToList();
        var social = Enumerable.Range(17, 4).Select(n => n + TestDatabase.ApiMigrationVersionOffset).ToList();
        Assert.Equal(social, versions.Where(v => social.Contains(v)).ToList());
        Assert.True(versions.IndexOf(social[0]) > versions.IndexOf(16 + TestDatabase.ApiMigrationVersionOffset), "017 must come after 016");
        Assert.Equal(versions.Order().ToList(), versions);
    }

    [SkippableFact]
    public async Task Clean_install_has_the_social_schema_and_keeps_the_two_api_roles_apart()
    {
        var db = await TestDatabase.CreateAsync(await ServerOrSkip(), "social_clean");

        Assert.True(await db.ScalarAsync<bool>("SELECT to_regclass('social.posts') IS NOT NULL"));
        Assert.True(await db.ScalarAsync<bool>("SELECT to_regclass('social.language_terms') IS NOT NULL"));
        Assert.True(await db.ScalarAsync<bool>("SELECT has_table_privilege('social_api_user', 'social.posts', 'INSERT')"));
        Assert.False(await db.ScalarAsync<bool>("SELECT has_table_privilege('social_api_user', 'social.posts', 'DELETE')"));
        Assert.False(await db.ScalarAsync<bool>("SELECT has_table_privilege('social_api_user', 'social.language_terms', 'INSERT')"));
        Assert.False(await db.ScalarAsync<bool>("SELECT has_table_privilege('social_api_user', 'app.fantasy_teams', 'SELECT')"));
        Assert.False(await db.ScalarAsync<bool>("SELECT has_table_privilege('social_api_user', 'app.users', 'INSERT')"));
        // The main API never uses the social schema.
        Assert.False(await db.ScalarAsync<bool>("SELECT has_schema_privilege('app_api_user', 'social', 'USAGE')"));

        // The social role logs in with the password the test set (in production Phatu sets it in the SQL editor).
        await using var social = new NpgsqlConnection(db.SocialConnectionString);
        await social.OpenAsync();
        await using var who = new NpgsqlCommand("SELECT current_user", social);
        Assert.Equal("social_api_user", await who.ExecuteScalarAsync());
    }

    [SkippableFact]
    public async Task Social_migrations_are_safe_to_rerun()
    {
        var db = await TestDatabase.CreateAsync(await ServerOrSkip(), "social_rerun");
        foreach (var pass in new[] { 1, 2 })
        {
            foreach (var (_, sql) in TestDatabase.Migrations().Where(m => m.Version >= 17 + TestDatabase.ApiMigrationVersionOffset)) await db.ExecAsync(sql);
        }
        Assert.True(await db.ScalarAsync<bool>("SELECT to_regclass('social.call_resolutions') IS NOT NULL"));
    }

    [SkippableTheory]
    [InlineData("social_schema_test.sql")]
    [InlineData("fan_zone_schema_test.sql")]   // 022
    [InlineData("halftime_awards_schema_test.sql")]   // 023
    public async Task Social_sql_behaviour_checks_pass(string file)
    {
        var db = await TestDatabase.CreateAsync(await ServerOrSkip(), "social_sql");
        var script = await File.ReadAllTextAsync(Path.Combine(TestDatabase.RepoRoot(), "tests", "db", "social", file));
        // psql meta-commands (\set, \echo) aren't SQL; everything else runs as written. A failed check raises.
        var sql = Regex.Replace(script, @"^\\.*$", "", RegexOptions.Multiline);

        var notices = new List<string>();
        await using var conn = new NpgsqlConnection(db.AdminConnectionString);
        conn.Notice += (_, e) => notices.Add(e.Notice.MessageText);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 120 };
        await cmd.ExecuteNonQueryAsync();

        Assert.Contains(notices, n => n.StartsWith("ok", StringComparison.Ordinal));
        Assert.DoesNotContain(notices, n => n.Contains("FAIL", StringComparison.Ordinal));
    }
}
