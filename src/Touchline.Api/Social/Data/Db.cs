using System.Data;
using System.Data.Common;
using System.Reflection;

namespace Touchline.Api.Social.Data;

/// <summary>
/// A small helper over <see cref="DbDataSource"/> for hand-written SQL with named parameters (@name).
/// Parameters come from an anonymous object (<c>new { id, body }</c>) or a dictionary; null becomes SQL NULL.
/// Each call outside a transaction opens and returns a pooled connection. <see cref="InTransactionAsync{T}"/>
/// runs work on one connection inside one transaction, which ledger writes need (CLAUDE.md, integrity rules).
/// No EF: the API's role may update only specific columns, and SQL written by hand makes that visible.
/// </summary>
public sealed class Db(DbDataSource source)
{
    public async Task<List<T>> QueryAsync<T>(string sql, object? args, Func<DbDataReader, T> map, CancellationToken ct = default)
    {
        await using var session = await OpenAsync(ct);
        return await session.QueryAsync(sql, args, map, ct);
    }

    public async Task<T?> SingleAsync<T>(string sql, object? args, Func<DbDataReader, T> map, CancellationToken ct = default)
    {
        await using var session = await OpenAsync(ct);
        return await session.SingleAsync(sql, args, map, ct);
    }

    public async Task<T?> ScalarAsync<T>(string sql, object? args = null, CancellationToken ct = default)
    {
        await using var session = await OpenAsync(ct);
        return await session.ScalarAsync<T>(sql, args, ct);
    }

    public async Task<int> ExecuteAsync(string sql, object? args = null, CancellationToken ct = default)
    {
        await using var session = await OpenAsync(ct);
        return await session.ExecuteAsync(sql, args, ct);
    }

    /// <summary>
    /// Runs <paramref name="work"/> in one transaction (READ COMMITTED unless given): committed when it returns,
    /// rolled back when it throws.
    /// </summary>
    public async Task<T> InTransactionAsync<T>(Func<DbSession, Task<T>> work, CancellationToken ct = default,
        IsolationLevel isolation = IsolationLevel.ReadCommitted)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(isolation, ct);
        var session = new DbSession(connection, transaction, ownsConnection: false);
        var result = await work(session);
        await transaction.CommitAsync(ct);
        return result;
    }

    public async Task InTransactionAsync(Func<DbSession, Task> work, CancellationToken ct = default) =>
        await InTransactionAsync<bool>(async s => { await work(s); return true; }, ct);

    private async Task<DbSession> OpenAsync(CancellationToken ct) =>
        new(await source.OpenConnectionAsync(ct), null, ownsConnection: true);
}

/// <summary>One open connection, optionally inside a transaction.</summary>
public sealed class DbSession(DbConnection connection, DbTransaction? transaction, bool ownsConnection) : IAsyncDisposable
{
    public DbTransaction? Transaction => transaction;

    public async Task<List<T>> QueryAsync<T>(string sql, object? args, Func<DbDataReader, T> map, CancellationToken ct = default)
    {
        await using var cmd = Command(sql, args);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct)) rows.Add(map(reader));
        return rows;
    }

    public async Task<T?> SingleAsync<T>(string sql, object? args, Func<DbDataReader, T> map, CancellationToken ct = default)
    {
        await using var cmd = Command(sql, args);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? map(reader) : default;
    }

    public async Task<T?> ScalarAsync<T>(string sql, object? args = null, CancellationToken ct = default)
    {
        await using var cmd = Command(sql, args);
        var value = await cmd.ExecuteScalarAsync(ct);
        return value is null or DBNull ? default : (T)Convert(value, typeof(T));
    }

    public async Task<int> ExecuteAsync(string sql, object? args = null, CancellationToken ct = default)
    {
        await using var cmd = Command(sql, args);
        return await cmd.ExecuteNonQueryAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (ownsConnection) await connection.DisposeAsync();
    }

    private DbCommand Command(string sql, object? args)
    {
        var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = transaction;
        foreach (var (name, value) in Parameters(args))
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    private static IEnumerable<(string Name, object? Value)> Parameters(object? args) => args switch
    {
        null => [],
        IReadOnlyDictionary<string, object?> dict => dict.Select(kv => (kv.Key, kv.Value)),
        _ => args.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => (p.Name, p.GetValue(args))),
    };

    private static object Convert(object value, Type target)
    {
        var type = Nullable.GetUnderlyingType(target) ?? target;
        return type.IsInstanceOfType(value) ? value : System.Convert.ChangeType(value, type, System.Globalization.CultureInfo.InvariantCulture);
    }
}

/// <summary>Reading columns by name, with SQL NULL as the type's default.</summary>
public static class Row
{
    public static T Get<T>(this DbDataReader r, string column)
    {
        var i = r.GetOrdinal(column);
        return r.IsDBNull(i) ? default! : r.GetFieldValue<T>(i);
    }

    public static T? Opt<T>(this DbDataReader r, string column) where T : struct
    {
        var i = r.GetOrdinal(column);
        return r.IsDBNull(i) ? null : r.GetFieldValue<T>(i);
    }

    public static bool Has(this DbDataReader r, string column)
    {
        for (var i = 0; i < r.FieldCount; i++)
        {
            if (string.Equals(r.GetName(i), column, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
