using Microsoft.Extensions.Options;
using Touchline.Api.Social.Services;

namespace Touchline.Api.Social.Workers;

/// <summary>The "Checkpoint" section.</summary>
public sealed class CheckpointOptions
{
    public const string SectionName = "Social:Checkpoint";

    public bool Enabled { get; set; } = true;

    /// <summary>Hour of the day (South African time, UTC+2) to make the daily checkpoint.</summary>
    public int Hour { get; set; } = 3;
}

/// <summary>
/// Makes the daily signed checkpoint at Checkpoint:Hour SAST (docs/integrity.md, "Checkpoints"). If the service was
/// down at that hour, it catches up on start. A checkpoint already made since the scheduled time (by another
/// instance, or by POST /admin/checkpoints) counts, so restarts and extra instances don't make extras.
/// </summary>
public sealed class CheckpointWorker(IServiceScopeFactory scopes, IOptions<CheckpointOptions> options, TimeProvider time, ILogger<CheckpointWorker> logger)
    : BackgroundService
{
    public static readonly TimeSpan Sast = TimeSpan.FromHours(2);

    /// <summary>The most recent scheduled time at or before <paramref name="now"/>.</summary>
    public static DateTimeOffset LastDue(DateTimeOffset now, int hour)
    {
        var local = now.ToOffset(Sast);
        var today = new DateTimeOffset(local.Year, local.Month, local.Day, Math.Clamp(hour, 0, 23), 0, 0, Sast);
        return (today <= local ? today : today.AddDays(-1)).ToUniversalTime();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled)
        {
            logger.LogInformation("Checkpoint worker is disabled (Checkpoint:Enabled=false)");
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            var due = LastDue(time.GetUtcNow(), options.Value.Hour);
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var verification = scope.ServiceProvider.GetRequiredService<VerificationService>();
                if (await verification.LastCheckpointAtAsync(stoppingToken) is not { } last || last < due)
                {
                    var checkpoint = await verification.CreateCheckpointAsync(stoppingToken);
                    logger.LogInformation("Checkpoint {Id}: {Chains} chains up to seq {LastSeq}, root {Root}",
                        checkpoint.Id, checkpoint.ChainCount, checkpoint.LastSeq, checkpoint.RootHash);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Checkpoint failed; retrying in 10 minutes");
                await Task.Delay(TimeSpan.FromMinutes(10), time, stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
                continue;
            }
            var next = due.AddDays(1) - time.GetUtcNow();
            await Task.Delay(next > TimeSpan.Zero ? next : TimeSpan.FromMinutes(1), time, stoppingToken).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }
}
