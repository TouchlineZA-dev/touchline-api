using Touchline.Api.Social.Data;

namespace Touchline.Api.Social.Services;

/// <summary>
/// What GET /api/v1/social/health reports. Background workers add their own entries through
/// <see cref="IHealthContributor"/> (registered as singletons), so this service doesn't need to know about them.
/// </summary>
public sealed class HealthService(Db db, IEnumerable<IHealthContributor> contributors, ILogger<HealthService> logger)
{
    public async Task<(bool Ok, Dictionary<string, object?> Body)> CheckAsync(CancellationToken ct)
    {
        var body = new Dictionary<string, object?>();
        bool databaseOk;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            databaseOk = await db.ScalarAsync<int>("SELECT 1", null, timeout.Token) == 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Health check: database unreachable");
            databaseOk = false;
        }
        body["status"] = databaseOk ? "ok" : "unavailable";
        body["database"] = databaseOk ? "ok" : "unreachable";
        foreach (var contributor in contributors)
        {
            body[contributor.Name] = await contributor.ReportAsync(ct);
        }
        return (databaseOk, body);
    }
}

/// <summary>A part of the service that reports its own state in GET /api/v1/social/health.</summary>
public interface IHealthContributor
{
    string Name { get; }

    Task<object?> ReportAsync(CancellationToken ct);
}
