using System.Net;
using Npgsql;

namespace Touchline.Social.TermImport;

/// <summary>
/// Replaces the contents of social.language_terms and social.link_rules in one transaction (all or nothing). Runs as
/// the owner role, never as the API's social_api_user (which can't write these tables).
/// </summary>
public static class TermLoader
{
    /// <summary>The environment variable the connection string is read from (never a command-line argument).</summary>
    public const string ConnectionVariable = "LANGUAGE_IMPORT_CONNECTION";

    /// <summary>True when the connection string points at this machine (localhost, 127.x, ::1).</summary>
    public static bool IsLocal(string connectionString)
    {
        var host = new NpgsqlConnectionStringBuilder(connectionString).Host ?? "";
        return host.Split(',').All(h =>
        {
            var name = h.Trim();
            return name.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                || (IPAddress.TryParse(name, out var ip) && IPAddress.IsLoopback(ip));
        }) && host.Length > 0;
    }

    public static async Task<(int Terms, int Rules)> ApplyAsync(string connectionString, ImportPlan plan, CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await Exec(conn, tx, "DELETE FROM social.link_rules", ct);
        await Exec(conn, tx, "DELETE FROM social.language_terms", ct);
        foreach (var t in plan.Terms)
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO social.language_terms (term, list, replacement, category, language) VALUES ($1, $2, $3, $4, $5)", conn, tx);
            cmd.Parameters.Add(new NpgsqlParameter { Value = t.Term });
            cmd.Parameters.Add(new NpgsqlParameter { Value = t.List });
            cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)t.Replacement ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)t.Category ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)t.Language ?? DBNull.Value });
            await cmd.ExecuteNonQueryAsync(ct);
        }
        foreach (var r in plan.Rules)
        {
            await using var cmd = new NpgsqlCommand("INSERT INTO social.link_rules (domain, rule, match, category) VALUES ($1, $2, $3, $4)", conn, tx);
            cmd.Parameters.Add(new NpgsqlParameter { Value = r.Domain });
            cmd.Parameters.Add(new NpgsqlParameter { Value = r.Rule });
            cmd.Parameters.Add(new NpgsqlParameter { Value = r.Match });
            cmd.Parameters.Add(new NpgsqlParameter { Value = (object?)r.Category ?? DBNull.Value });
            await cmd.ExecuteNonQueryAsync(ct);
        }
        await tx.CommitAsync(ct);
        return (plan.Terms.Count, plan.Rules.Count);
    }

    private static async Task Exec(NpgsqlConnection conn, NpgsqlTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
