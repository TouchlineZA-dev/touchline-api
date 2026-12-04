using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Touchline.Api.Social;
using Touchline.Api.Tests.Auth;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social;

/// <summary>
/// Social:Enabled defaults to false, and then the API behaves exactly as without the module: no social routes (404),
/// no /hubs/live, no social background workers and no social database connection. No database is needed: nothing
/// social may touch one.
/// </summary>
public sealed class SocialSwitchOffTests
{
    private const string NoDatabase = "Host=127.0.0.1;Port=1;Database=none;Username=app_api_user;Password=none;Timeout=2;Pooling=false";

    /// <summary>The API as deployed today: Social:Enabled not set at all.</summary>
    private static TestApiFactory Default() => new(NoDatabase, new TestTokens());

    /// <summary>
    /// Off explicitly, with a social connection string that can't even be parsed: if anything social read it, startup
    /// or the request would fail.
    /// </summary>
    private static TestApiFactory ExplicitlyOff() => new(NoDatabase, new TestTokens(), settings: new Dictionary<string, string>
    {
        ["Social:Enabled"] = "false",
        ["ConnectionStrings:Social"] = "this is not a connection string",
    });

    public static TheoryData<string, string> SocialRoutes => new()
    {
        { "GET", "/api/v1/social/health" },
        { "GET", "/api/v1/social/health/live" },
        { "GET", "/api/v1/social/threads" },
        { "POST", "/api/v1/social/threads" },
        { "POST", "/api/v1/social/calls" },
        { "GET", "/api/v1/social/fixtures/1/rooms" },
        { "POST", "/api/v1/social/rooms/1/messages" },
        { "POST", "/api/v1/social/reports" },
        { "GET", "/api/v1/social/me" },
        { "GET", "/api/v1/social/integrity/keys" },
        { "DELETE", "/api/v1/social/posts/1" },
        { "DELETE", "/api/v1/social/rooms/1/messages/1" },
        { "PATCH", "/api/v1/social/rooms/1" },
        { "POST", "/api/v1/social/rooms/1/close" },
        { "PUT", "/api/v1/social/blocks/1" },
        { "GET", "/api/v1/social/blocks" },
        { "GET", "/api/v1/social/me/replies" },
        { "PUT", "/api/v1/social/fixtures/1/pick" },
        { "GET", "/api/v1/social/fixtures/1/insight" },
        { "GET", "/api/v1/social/insight/track-record" },
        { "PUT", "/api/v1/social/fixtures/1/pick/halftime" },
        { "GET", "/api/v1/social/fixtures/1/motm" },
        { "PUT", "/api/v1/social/fixtures/1/motm" },
        { "GET", "/api/v1/social/gameweeks/1/motw" },
        { "PUT", "/api/v1/social/gameweeks/1/motw" },
        { "GET", "/api/v1/social/awards" },
        { "GET", "/api/v1/social/fixtures/1/stats" },
    };

    [Theory]
    [MemberData(nameof(SocialRoutes))]
    public async Task Social_routes_are_404_by_default(string method, string path)
    {
        using var api = Default();
        var tokens = new TestTokens();
        using var client = api.ClientWithToken(tokens.Create(Guid.NewGuid(), null));
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = method is "POST" or "PUT" or "PATCH" ? JsonContent("{}") : null });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [MemberData(nameof(SocialRoutes))]
    public async Task Social_routes_are_404_when_explicitly_off(string method, string path)
    {
        using var api = ExplicitlyOff();
        var response = await api.CreateClient().SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = method is "POST" or "PUT" or "PATCH" ? JsonContent("{}") : null });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task The_live_hub_does_not_exist()
    {
        using var api = Default();
        var client = api.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/hubs/live/negotiate?negotiateVersion=1", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/hubs/live")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/hubs/live?access_token=x")).StatusCode);

        var endpoints = api.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => "/" + e.RoutePattern.RawText).ToList();
        Assert.DoesNotContain(endpoints, e => e.StartsWith("/hubs", StringComparison.Ordinal));
        Assert.DoesNotContain(endpoints, e => e.StartsWith("/api/v1/social", StringComparison.Ordinal));
        Assert.Contains(endpoints, e => e.StartsWith("/api/v1/gameweeks", StringComparison.Ordinal));   // the API itself is there
    }

    [Fact]
    public void No_social_worker_or_social_connection_is_registered()
    {
        using var api = ExplicitlyOff();
        var hosted = api.Services.GetServices<IHostedService>().Select(s => s.GetType()).ToList();
        Assert.DoesNotContain(hosted, t => t.Namespace?.StartsWith("Touchline.Api.Social", StringComparison.Ordinal) == true);

        // No social data source exists, so no social connection can be opened.
        Assert.Null(api.Services.GetService<SocialDataSource>());
        Assert.Null(api.Services.GetService<Touchline.Api.Social.Data.Db>());
        Assert.Null(api.Services.GetService<Touchline.Api.Social.Services.IntegrityKeys>());
        Assert.Null(api.Services.GetService<Microsoft.AspNetCore.SignalR.IHubContext<Touchline.Api.Social.Hubs.LiveHub>>());
    }

    [Fact]
    public async Task The_openapi_document_has_no_social_routes()
    {
        using var api = Default();
        var doc = JsonDocument.Parse(await api.CreateClient().GetStringAsync("/openapi/v1.json"));
        var paths = doc.RootElement.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        Assert.NotEmpty(paths);
        Assert.DoesNotContain(paths, p => p.StartsWith("/api/v1/social", StringComparison.Ordinal));
    }

    [Fact]
    public void Social_enabled_defaults_to_false()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        Assert.False(SocialOptions.IsEnabled(config));
        Assert.False(new SocialOptions().Enabled);
    }

    private static StringContent JsonContent(string json) => new(json, System.Text.Encoding.UTF8, "application/json");
}

/// <summary>
/// With Social:Enabled = true, social workers start, and the module never uses the main API connection: it refuses to
/// start when ConnectionStrings:Social is missing or logs in as app_api_user.
/// </summary>
public sealed class SocialSwitchOnTests
{
    [Fact]
    public void Social_workers_are_registered_when_on()
    {
        using var api = new SocialApiFactory(SocialApiFactory.NoDatabase, new TestTokens(), settings: Support.PostgresFixture.DefaultSettings);
        var hosted = api.Services.GetServices<IHostedService>().Select(s => s.GetType().Name).ToList();
        foreach (var worker in new[] { "IntegrityVerifier", "LiveFeedPump", "CallResolutionWorker", "CheckpointWorker", "HubSessionMonitor" })
        {
            Assert.Contains(worker, hosted);
        }
        Assert.NotNull(api.Services.GetService<SocialDataSource>());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Host=127.0.0.1;Port=1;Database=none;Username=app_api_user;Password=none")]
    [InlineData("Host=127.0.0.1;Port=1;Database=none;Username=postgres;Password=none")]
    public void The_module_refuses_to_start_without_its_own_connection(string? social)
    {
        using var api = new SocialApiFactory(social!, new TestTokens(), settings: Support.PostgresFixture.DefaultSettings);
        var ex = Assert.ThrowsAny<Exception>(() => api.Services);
        Assert.Contains("ConnectionStrings:Social", ex.GetBaseException().Message);
    }

    [Fact]
    public void The_social_connection_is_separate_from_the_main_one()
    {
        using var api = new SocialApiFactory(SocialApiFactory.NoDatabase, new TestTokens(), settings: Support.PostgresFixture.DefaultSettings);
        var social = api.Services.GetRequiredService<SocialDataSource>().Source.ConnectionString;
        Assert.Contains("social_api_user", social);
        Assert.DoesNotContain("app_api_user", social);
    }
}

/// <summary>Social on, end to end on a real database: thread → post → Call → room message (REST and the live hub).</summary>
[Collection(DbCollection.Name)]
public sealed class SocialSmokeTests(Support.PostgresFixture db)
{
    [SkippableFact]
    public async Task Thread_post_call_and_room_message_work_end_to_end()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var api = db.Api;
        var fan = await db.NewUserAsync();
        var friend = await db.NewUserAsync();
        // Kickoff in two hours: Calls are open and the room's chat is open (it opens three hours before).
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(2), home: "Harbour", away: "Lions");

        // Thread and a reply.
        var thread = (await api.PostJson("/api/v1/social/threads", new { title = "Harbour v Lions", body = "Who starts up front?" }, fan.Token))
            .Expect(HttpStatusCode.Created).Body;
        var threadId = thread.GetProperty("thread").Long("id");
        var reply = (await api.PostJson($"/api/v1/social/threads/{threadId}/posts", new { body = "Nkosi, surely." }, friend.Token))
            .Expect(HttpStatusCode.Created).Body;
        var posts = (await api.GetJson($"/api/v1/social/threads/{threadId}/posts")).Expect(HttpStatusCode.OK).Body;
        Assert.Contains(posts.GetProperty("items").EnumerateArray(), p => p.Long("id") == reply.Long("id"));

        // A Call on the match, and a vote on it.
        var call = (await api.PostJson("/api/v1/social/calls", new { fixtureId = fixture.Id, template = "match_result", @params = new { pick = "home" }, confidence = 80, reasoning = "Harbour at home." }, fan.Token))
            .Expect(HttpStatusCode.Created).Body;
        var callId = call.Long("id");
        (await api.PutJson($"/api/v1/social/calls/{callId}/vote", new { side = "disagree" }, friend.Token)).Expect(HttpStatusCode.OK);
        Assert.Equal("open", (await api.GetJson($"/api/v1/social/calls/{callId}")).Expect(HttpStatusCode.OK).Body.Str("status"));

        // The match's public room: a REST message reaches a fan listening on the hub.
        var roomId = (await api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", fan.Token)).Expect(HttpStatusCode.OK).Body[0].Long("id");
        await using var listener = await HubClient.ConnectAsync(api, friend.Token);
        var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.On<JsonElement>("message", m => received.TrySetResult(m));
        await listener.InvokeAsync<JsonElement>("JoinRoom", roomId);

        var sent = (await api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "Come on Harbour!" }, fan.Token)).Expect(HttpStatusCode.Created).Body;
        var pushed = await received.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(sent.Long("id"), pushed.Long("id"));
        Assert.Equal("Come on Harbour!", pushed.Str("body"));
        var history = (await api.GetJson($"/api/v1/social/rooms/{roomId}/messages")).Expect(HttpStatusCode.OK).Body;
        Assert.Contains(history.EnumerateArray(), m => m.Long("id") == sent.Long("id"));

        // Everything written is signed into the ledger and verifies.
        Assert.True((await api.GetJson($"/api/v1/social/integrity/records/post/{reply.Long("id")}")).Expect(HttpStatusCode.OK).Body.Bool("ok"));
    }
}
