using Npgsql;
using ApiTestDatabase = Touchline.Api.Tests.Db.TestDatabase;

namespace Touchline.Api.Tests.Social.Support;

/// <summary>A disposable database for social tests: an admin connection for seeding and the social module's restricted one.</summary>
/// <param name="AdminConnectionString">Superuser. Seeds football and app rows the social module can't write.</param>
/// <param name="ApiConnectionString">social_api_user (ConnectionStrings:Social), with exactly the grants and RLS migrations 017–020 give it.</param>
/// <param name="TouchlineConnectionString">app_api_user (ConnectionStrings:Touchline): the main API's own connection.</param>
public sealed record TestDb(string Name, string AdminConnectionString, string ApiConnectionString, string TouchlineConnectionString);

/// <summary>
/// The social tests' view of the shared test database builder (Db/TestDatabase.cs): the pinned touchline-sync Flyway
/// schema, then this repo's pending API migrations, then the social migrations 017–020, in that order, on a throwaway
/// server (TOUCHLINE_TEST_PG or Testcontainers). Social migration numbers from social_interactive (001–004) map to
/// docs/migrations 017–020.
/// </summary>
public static class TestDatabase
{
    /// <summary>docs/migrations 017 (social 001) is Flyway version 53 in the combined test list.</summary>
    private const int FirstSocialVersion = 17 + ApiTestDatabase.ApiMigrationVersionOffset;

    public static Task<(string? Server, string? SkipReason)> ServerAsync() => ApiTestDatabase.ServerAsync();

    /// <summary>A new database with every migration, then <paramref name="extraScripts"/> as admin.</summary>
    public static Task<TestDb> CreateAsync(string server, string prefix, params string[] extraScripts) => CreateAsync(server, prefix, null, extraScripts);

    /// <summary>
    /// As above, as if social migration <paramref name="skipMigration"/> (social_interactive's number, e.g. "002" for
    /// 018) weren't live yet: it and every later social migration (they depend on it) are left out.
    /// </summary>
    public static async Task<TestDb> CreateAsync(string server, string prefix, string? skipMigration, params string[] extraScripts)
    {
        int? upTo = skipMigration is null ? null : FirstSocialVersion + int.Parse(skipMigration, System.Globalization.CultureInfo.InvariantCulture) - 2;
        var db = await ApiTestDatabase.CreateAsync(server, prefix, upTo, extraScripts);
        return new TestDb(db.Name, db.AdminConnectionString, db.SocialConnectionString, db.ApiConnectionString);
    }

    /// <summary>Runs SQL on the admin connection (seeding football/app rows, simulating the other services).</summary>
    public static async Task ExecAsync(this TestDb db, string sql, params object?[] args)
    {
        await using var conn = new NpgsqlConnection(db.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.Add(new NpgsqlParameter { Value = arg ?? DBNull.Value });
        await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<T> ScalarAsync<T>(this TestDb db, string sql, params object?[] args)
    {
        await using var conn = new NpgsqlConnection(db.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.Add(new NpgsqlParameter { Value = arg ?? DBNull.Value });
        var value = await cmd.ExecuteScalarAsync();
        return value is null or DBNull ? default! : (T)value;
    }

    public static string RepoRoot() => ApiTestDatabase.RepoRoot();
}
