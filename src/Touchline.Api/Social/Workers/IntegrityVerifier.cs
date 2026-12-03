using Microsoft.Extensions.Options;
using Touchline.Api.Social.Services;

namespace Touchline.Api.Social.Workers;

/// <summary>
/// Runs the integrity verifier every IntegrityVerifier:PollSeconds (default 60): walks every chain from where it last
/// stopped and hides and reports anything that fails (review M5). A failed pass is logged and retried.
/// </summary>
public sealed class IntegrityVerifier(IServiceScopeFactory scopes, IntegrityStatus status, IOptions<IntegrityVerifierOptions> options,
    ILogger<IntegrityVerifier> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Integrity verifier is disabled (IntegrityVerifier:Enabled=false)");
            return;
        }
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(5, options.Value.PollSeconds)));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var pass = await scope.ServiceProvider.GetRequiredService<IntegrityVerificationService>().RunPassAsync(stoppingToken);
                if (pass.Failures > 0)
                {
                    logger.LogCritical("Integrity verifier: {Failures} failures in {Entries} entries across {Chains} chains", pass.Failures, pass.Entries, pass.Chains);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                status.Failed(ex);
                logger.LogError(ex, "Integrity verifier pass failed; retrying next interval");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
