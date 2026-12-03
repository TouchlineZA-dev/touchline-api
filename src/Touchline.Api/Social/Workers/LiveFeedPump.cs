using Microsoft.Extensions.Options;
using Touchline.Api.Social.Services;

namespace Touchline.Api.Social.Workers;

/// <summary>
/// Runs a live feed pass every LiveFeed:PollSeconds (default 10). Never crashes the host: a failed pass is logged,
/// recorded in GET /api/v1/social/health (liveFeed.lastError) and retried next time.
/// </summary>
public sealed class LiveFeedPump(LiveFeedService feed, LiveFeedStatus status, IOptions<LiveFeedOptions> options, ILogger<LiveFeedPump> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Live feed pump is disabled (LiveFeed:Enabled=false)");
            return;
        }
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.PollSeconds)));
        do
        {
            try
            {
                var result = await feed.RunPassAsync(stoppingToken);
                status.Passed(result.Inserted);
                if (result.Inserted > 0) logger.LogInformation("Live feed: {Inserted} new items across {Fixtures} fixtures", result.Inserted, result.Fixtures);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                status.Failed(ex);
                logger.LogError(ex, "Live feed pass failed; retrying next interval");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
