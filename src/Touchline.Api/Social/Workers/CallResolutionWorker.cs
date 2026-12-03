using Microsoft.Extensions.Options;
using Touchline.Api.Social.Services;

namespace Touchline.Api.Social.Workers;

/// <summary>Resolves and scores Calls every Resolution:PollMinutes (default 5). A failed pass is logged and retried.</summary>
public sealed class CallResolutionWorker(IServiceScopeFactory scopes, IOptions<ResolutionOptions> options, ILogger<CallResolutionWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Call resolution worker is disabled (Resolution:Enabled=false)");
            return;
        }
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(1, options.Value.PollMinutes)));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var pass = await scope.ServiceProvider.GetRequiredService<CallResolutionService>().RunPassAsync(stoppingToken);
                if (pass.Resolved > 0 || pass.IntegrityFailures > 0)
                {
                    logger.LogInformation("Call resolution: {Resolved} resolved, {Pending} waiting, {Failures} integrity failures",
                        pass.Resolved, pass.Pending, pass.IntegrityFailures);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Call resolution pass failed; retrying next interval");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
