namespace Touchline.Api.Social.Services;

/// <summary>
/// Caps how many chain walks (up to 5000 signature checks each) run at the same time in this process, whatever the
/// callers' IPs or tokens, so public verification can't saturate the CPU (review 2026-11-28, H1). A walk that can't
/// start straight away is refused with 429 rate_limited; the caller retries.
/// </summary>
public sealed class VerificationGate(Microsoft.Extensions.Options.IOptions<SocialRateLimitOptions> options)
{
    private readonly SemaphoreSlim _slots = new(Math.Max(1, options.Value.ConcurrentChainVerifications));

    public async Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        if (!_slots.Wait(0))
        {
            throw new ApiProblem(StatusCodes.Status429TooManyRequests, "rate_limited", "Too many requests",
                "Chain verification is busy. Try again in a few seconds.");
        }
        try
        {
            return await work();
        }
        finally
        {
            _slots.Release();
        }
    }
}
