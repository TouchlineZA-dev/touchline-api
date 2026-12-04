using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace Touchline.Api.Social;

/// <summary>
/// Social rate limits ("Social:RateLimits" section). Signed-in callers are limited per user (token sub), others per IP.
/// Separate from the API's "RateLimits" section, whose limits the social module never changes.
/// </summary>
public sealed class SocialRateLimitOptions
{
    public const string SectionName = "Social:RateLimits";

    public int PostsPerMinute { get; set; } = 10;
    public int ThreadsPerTenMinutes { get; set; } = 3;
    public int VotesPerMinute { get; set; } = 60;
    public int CallsPerHour { get; set; } = 10;
    public int ReportsPerHour { get; set; } = 20;
    public int RoomWritesPerMinute { get; set; } = 10;      // creating and joining private rooms
    public int AnonymousPerMinute { get; set; } = 300;      // every social route and the hub, per IP (no valid token, including an invalid one)
    public int SignedInPerMinute { get; set; } = 600;       // every social route and the hub, per signed-in user (token sub)
    public int VerificationsPerMinute { get; set; } = 10;   // the CPU-heavy public verification routes, per caller
    public int ConcurrentChainVerifications { get; set; } = 2; // chain walks running at once, whole process
    public int MessagesPerTenSeconds { get; set; } = 5;     // room messages (hub and REST), per user
    public int ReactionsPerSecond { get; set; } = 1;        // hub reactions, per user
    public int JoinsPerTenSeconds { get; set; } = 10;       // hub JoinRoom, per user (social review L1)
    public int PicksPerMinute { get; set; } = 10;           // win-prediction picks (022)
}

/// <summary>
/// Named policies for [EnableRateLimiting] on social routes. A refusal is 429 with code rate_limited, like the rest of
/// the API. Added next to the API's policies (Operations.cs) without changing them: the API's global limiter and its
/// 429 response stay exactly as they are for every non-social route.
/// </summary>
public static class SocialRateLimitPolicies
{
    public const string Posts = "social-posts";
    public const string Threads = "social-threads";
    public const string Votes = "social-votes";
    public const string Calls = "social-calls";
    public const string Reports = "social-reports";
    public const string RoomWrites = "social-room-writes";
    public const string Verification = "social-verification";
    public const string Picks = "social-picks";

    public static IServiceCollection AddSocialRateLimits(this IServiceCollection services, IConfiguration config)
    {
        var o = config.GetSection(SocialRateLimitOptions.SectionName).Get<SocialRateLimitOptions>() ?? new SocialRateLimitOptions();
        services.Configure<SocialRateLimitOptions>(config.GetSection(SocialRateLimitOptions.SectionName));
        // Runs after the API's AddRateLimiter configuration (registered earlier in Program.cs), so the API's global
        // limiter and OnRejected are already set and are wrapped, not replaced.
        return services.Configure<RateLimiterOptions>(limiter =>
        {
            var apiRejected = limiter.OnRejected;
            limiter.OnRejected = (context, ct) => SocialPaths.Matches(context.HttpContext.Request.Path)
                ? RejectAsync(context, ct)
                : apiRejected?.Invoke(context, ct) ?? ValueTask.CompletedTask;

            limiter.AddPolicy(Posts, ctx => PerCaller(ctx, Posts, o.PostsPerMinute, TimeSpan.FromMinutes(1)));
            limiter.AddPolicy(Threads, ctx => PerCaller(ctx, Threads, o.ThreadsPerTenMinutes, TimeSpan.FromMinutes(10)));
            limiter.AddPolicy(Votes, ctx => PerCaller(ctx, Votes, o.VotesPerMinute, TimeSpan.FromMinutes(1)));
            limiter.AddPolicy(Calls, ctx => PerCaller(ctx, Calls, o.CallsPerHour, TimeSpan.FromHours(1)));
            limiter.AddPolicy(Reports, ctx => PerCaller(ctx, Reports, o.ReportsPerHour, TimeSpan.FromHours(1)));
            limiter.AddPolicy(RoomWrites, ctx => PerCaller(ctx, RoomWrites, o.RoomWritesPerMinute, TimeSpan.FromMinutes(1)));
            limiter.AddPolicy(Verification, ctx => PerCaller(ctx, Verification, o.VerificationsPerMinute, TimeSpan.FromMinutes(1)));
            limiter.AddPolicy(Picks, ctx => PerCaller(ctx, Picks, o.PicksPerMinute, TimeSpan.FromMinutes(1)));

            // Every social request has a limit. The partition comes from the VERIFIED token (the limiter runs after
            // authentication): a valid token is limited per user, anything else (no token, an invalid or expired one,
            // hub negotiation without a token) per IP, so sending any Authorization header doesn't switch it off (social
            // review 2026-11-28, H1). Non-social routes get no social limit, so they see only the API's own limiter.
            var social = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                !SocialPaths.Matches(ctx.Request.Path)
                    ? RateLimitPartition.GetNoLimiter("not-social")
                    : ctx.User.Identity?.IsAuthenticated == true && ctx.User.FindFirst("sub")?.Value is { } sub
                        ? RateLimitPartition.GetFixedWindowLimiter("social-user:" + sub,
                            _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, o.SignedInPerMinute), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
                        : RateLimitPartition.GetFixedWindowLimiter("social-ip:" + ctx.Connection.RemoteIpAddress,
                            _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, o.AnonymousPerMinute), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            limiter.GlobalLimiter = limiter.GlobalLimiter is { } api ? PartitionedRateLimiter.CreateChained(api, social) : social;
        });
    }

    private static async ValueTask RejectAsync(OnRejectedContext context, CancellationToken ct)
    {
        var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? (int)Math.Ceiling(wait.TotalSeconds) : 60;
        context.HttpContext.Response.Headers.RetryAfter = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
        context.HttpContext.Response.ContentType = "application/problem+json";
        await context.HttpContext.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            type = "https://tools.ietf.org/html/rfc6585#section-4", title = "Too many requests", status = 429,
            detail = "Slow down and try again shortly.", code = "rate_limited",
        }), ct);
    }

    /// <summary>
    /// One sliding window per caller and policy: the verified token's sub, else the client IP (public routes such as
    /// verification are called anonymously).
    /// </summary>
    private static RateLimitPartition<string> PerCaller(HttpContext ctx, string policy, int limit, TimeSpan window) =>
        RateLimitPartition.GetSlidingWindowLimiter(
            policy + ":" + (ctx.User.Identity?.IsAuthenticated == true && ctx.User.FindFirst("sub")?.Value is { } sub ? "user:" + sub : "ip:" + ctx.Connection.RemoteIpAddress),
            _ => new SlidingWindowRateLimiterOptions { PermitLimit = Math.Max(1, limit), Window = window, SegmentsPerWindow = 6, QueueLimit = 0 });
}
