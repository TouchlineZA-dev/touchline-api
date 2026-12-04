using Microsoft.Extensions.Options;
using Touchline.Api.Social.Services.Insight;

namespace Touchline.Api.Social.Workers;

/// <summary>The "Social:Insight" section.</summary>
public sealed class InsightOptions
{
    public const string SectionName = "Social:Insight";

    /// <summary>The background pass that freezes picks into a signed snapshot after kickoff.</summary>
    public bool SnapshotEnabled { get; set; } = true;

    public int SnapshotPollSeconds { get; set; } = 60;

    /// <summary>How far back the pass looks for fixtures that kicked off without a snapshot.</summary>
    public int SnapshotLookbackDays { get; set; } = 3;
}

/// <summary>
/// Takes the kickoff snapshot (signed pick_snapshot) for fixtures that have kicked off. Reading a fixture's insight after
/// kickoff also takes it if this pass hasn't yet, so the pass only keeps snapshots timely for the track record.
/// </summary>
public sealed class PickSnapshotWorker(IServiceScopeFactory scopes, IOptions<InsightOptions> options, ILogger<PickSnapshotWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.SnapshotEnabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(10, options.Value.SnapshotPollSeconds)));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var taken = await scope.ServiceProvider.GetRequiredService<InsightService>().SnapshotPassAsync(options.Value.SnapshotLookbackDays, stoppingToken);
                if (taken > 0) logger.LogInformation("Took {Count} pick snapshots", taken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Pick snapshot pass failed; retrying next interval");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
