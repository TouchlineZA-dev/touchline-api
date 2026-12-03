using Touchline.Api.Tests.Auth;
using System.Net;
using Microsoft.Extensions.Options;
using Touchline.Api.Social;
using Touchline.Api.Social.Services;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Api;

/// <summary>
/// Regression tests for review 2026-11-28 H1 (any Authorization header switched the anonymous limit off, and public
/// chain verification could saturate the CPU) and M6 (behind a proxy, every anonymous client shared one IP bucket).
/// None needs a database: the limiter refuses before any database work.
/// </summary>
public sealed class RateLimitTests
{
    private static SocialApiFactory Api(TestTokens tokens, params (string Key, string Value)[] settings) =>
        new(SocialApiFactory.NoDatabase, tokens, settings: settings.ToDictionary(s => s.Key, s => (string?)s.Value));

    private static async Task<HttpStatusCode> Get(HttpClient client, string url, string? authorization = null, string? forwardedFor = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (authorization is not null) request.Headers.TryAddWithoutValidation("Authorization", authorization);
        if (forwardedFor is not null) request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        return (await client.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task An_invalid_authorization_header_doesnt_switch_off_the_anonymous_limit()
    {
        using var api = Api(new TestTokens(), ("Social:RateLimits:AnonymousPerMinute", "3"));
        var client = api.CreateClient();
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, await Get(client, "/api/v1/social/health/live", "x"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Get(client, "/api/v1/social/health/live", "Bearer not.a.token"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Get(client, "/api/v1/social/health/live"));
    }

    [Fact]
    public async Task Signed_in_callers_are_limited_per_user()
    {
        var tokens = new TestTokens();
        using var api = Api(tokens, ("Social:RateLimits:SignedInPerMinute", "3"), ("Social:RateLimits:AnonymousPerMinute", "100"));
        var client = api.CreateClient();
        var alice = "Bearer " + tokens.Create(Guid.NewGuid(), null);
        for (var i = 0; i < 3; i++) Assert.Equal(HttpStatusCode.OK, await Get(client, "/api/v1/social/health/live", alice));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Get(client, "/api/v1/social/health/live", alice));
        Assert.Equal(HttpStatusCode.OK, await Get(client, "/api/v1/social/health/live", "Bearer " + tokens.Create(Guid.NewGuid(), null)));
        Assert.Equal(HttpStatusCode.OK, await Get(client, "/api/v1/social/health/live"));
    }

    [Fact]
    public async Task Public_verification_has_its_own_tight_limit()
    {
        using var api = Api(new TestTokens(), ("Social:RateLimits:VerificationsPerMinute", "2"));
        var client = api.CreateClient();
        // The first two get past the limiter (and fail on the missing database); the third is refused before it.
        Assert.NotEqual(HttpStatusCode.TooManyRequests, await Get(client, "/api/v1/social/integrity/chains/threads/verify?limit=5000"));
        Assert.NotEqual(HttpStatusCode.TooManyRequests, await Get(client, "/api/v1/social/integrity/records/post/1"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Get(client, "/api/v1/social/integrity/chains/threads/verify?limit=5000"));
        // Other public routes aren't affected.
        Assert.Equal(HttpStatusCode.OK, await Get(client, "/api/v1/social/integrity/keys"));
    }

    [Fact]
    public async Task Only_a_few_chain_walks_run_at_once_whoever_asks()
    {
        var gate = new VerificationGate(Options.Create(new SocialRateLimitOptions { ConcurrentChainVerifications = 2 }));
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = gate.RunAsync(() => release.Task);
        var second = gate.RunAsync(() => release.Task);
        var refused = await Assert.ThrowsAsync<ApiProblem>(() => gate.RunAsync(() => Task.FromResult(3)));
        Assert.Equal(("rate_limited", 429), (refused.Code, refused.Status));
        release.SetResult(1);
        await Task.WhenAll(first, second);
        Assert.Equal(3, await gate.RunAsync(() => Task.FromResult(3)));   // slots are released
    }

    [Fact]
    public async Task Behind_the_proxy_each_client_ip_has_its_own_bucket_and_spoofed_hops_are_ignored()
    {
        using var api = Api(new TestTokens(), ("Social:RateLimits:AnonymousPerMinute", "2"), ("Social:BehindProxy", "true"));
        var client = api.CreateClient();
        Assert.Equal(HttpStatusCode.OK, await Get(client, "/api/v1/social/health/live", forwardedFor: "203.0.113.7"));
        Assert.Equal(HttpStatusCode.OK, await Get(client, "/api/v1/social/health/live", forwardedFor: "203.0.113.7"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await Get(client, "/api/v1/social/health/live", forwardedFor: "203.0.113.7"));
        // A client can't escape by putting a fake address first: only the hop the proxy appended counts.
        Assert.Equal(HttpStatusCode.TooManyRequests, await Get(client, "/api/v1/social/health/live", forwardedFor: "198.51.100.99, 203.0.113.7"));
        // A different client is unaffected.
        Assert.Equal(HttpStatusCode.OK, await Get(client, "/api/v1/social/health/live", forwardedFor: "198.51.100.20"));
    }
}
