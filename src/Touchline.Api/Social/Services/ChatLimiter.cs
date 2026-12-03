using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace Touchline.Api.Social.Services;

/// <summary>
/// Per-user limits for chat, shared by the hub and the REST fallback (ASP.NET's HTTP rate limiter doesn't see hub
/// method calls): messages 5 per 10 seconds, reactions 1 per second. Per instance, like the SignalR groups.
/// </summary>
public sealed class ChatLimiter : IDisposable
{
    private readonly PartitionedRateLimiter<int> _messages;
    private readonly PartitionedRateLimiter<int> _reactions;
    private readonly PartitionedRateLimiter<int> _joins;

    public ChatLimiter(IOptions<SocialRateLimitOptions> options)
    {
        var o = options.Value;
        _messages = PartitionedRateLimiter.Create<int, int>(user => RateLimitPartition.GetSlidingWindowLimiter(user, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, o.MessagesPerTenSeconds), Window = TimeSpan.FromSeconds(10), SegmentsPerWindow = 10, QueueLimit = 0,
        }));
        _reactions = PartitionedRateLimiter.Create<int, int>(user => RateLimitPartition.GetFixedWindowLimiter(user, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, o.ReactionsPerSecond), Window = TimeSpan.FromSeconds(1), QueueLimit = 0,
        }));
        _joins = PartitionedRateLimiter.Create<int, int>(user => RateLimitPartition.GetSlidingWindowLimiter(user, _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = Math.Max(1, o.JoinsPerTenSeconds), Window = TimeSpan.FromSeconds(10), SegmentsPerWindow = 10, QueueLimit = 0,
        }));
    }

    /// <summary>Hub JoinRoom (review L1): each join reads the history and the whole feed.</summary>
    public void RequireJoin(int userId)
    {
        using var lease = _joins.AttemptAcquire(userId);
        if (!lease.IsAcquired) throw new ApiProblem(StatusCodes.Status429TooManyRequests, "rate_limited", "Too many requests", "You're joining rooms too fast. Wait a few seconds.");
    }

    public void RequireMessage(int userId)
    {
        using var lease = _messages.AttemptAcquire(userId);
        if (!lease.IsAcquired) throw new ApiProblem(StatusCodes.Status429TooManyRequests, "rate_limited", "Too many requests", "You're sending messages too fast. Wait a few seconds.");
    }

    public void RequireReaction(int userId)
    {
        using var lease = _reactions.AttemptAcquire(userId);
        if (!lease.IsAcquired) throw new ApiProblem(StatusCodes.Status429TooManyRequests, "rate_limited", "Too many requests", "One reaction per second.");
    }

    public void Dispose()
    {
        _messages.Dispose();
        _reactions.Dispose();
        _joins.Dispose();
    }
}
