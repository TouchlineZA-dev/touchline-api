using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Touchline.Api.Tests.Auth;
using Touchline.Api.Users;

namespace Touchline.Api.Tests.Social.Support;

/// <summary>
/// The real API pipeline (Program.cs) with the social module switched on (Social:Enabled = true), pointed at a test
/// database and a test Supabase project. Runs as environment "Testing", so no .env or appsettings.Development apply.
/// Every outbound HTTP request goes through <see cref="OutboundGuard"/>: only the Supabase JWKS endpoint is allowed
/// (architecture rule: the API never calls another service).
/// </summary>
/// <param name="connectionString">ConnectionStrings:Social (social_api_user).</param>
/// <param name="touchlineConnectionString">ConnectionStrings:Touchline (app_api_user); a placeholder to nothing when not given.</param>
public sealed class SocialApiFactory(string connectionString, TestTokens tokens, TimeProvider? time = null,
    IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? services = null, string environment = "Testing",
    string? touchlineConnectionString = null) : WebApplicationFactory<Program>
{
    /// <summary>A social connection string to nothing: for tests that must not need a database.</summary>
    public const string NoDatabase = "Host=127.0.0.1;Port=1;Database=none;Username=social_api_user;Password=none;Timeout=2;Pooling=false";

    /// <summary>The main API's connection when a test doesn't need it: nothing listens there.</summary>
    public const string NoTouchlineDatabase = "Host=127.0.0.1;Port=1;Database=none;Username=app_api_user;Password=none;Timeout=2;Pooling=false";

    public OutboundGuard Outbound { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.UseSetting("Social:Enabled", "true");
        builder.UseSetting("ConnectionStrings:Social", connectionString);
        builder.UseSetting("ConnectionStrings:Touchline", touchlineConnectionString ?? NoTouchlineDatabase);
        builder.UseSetting("Supabase:Url", TestTokens.ProjectUrl);
        builder.UseSetting("Supabase:JwtSecret", "");
        builder.UseSetting("Social:Insight:SnapshotEnabled", "false"); // tests take snapshots explicitly
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>()) builder.UseSetting(key, value);

        builder.ConfigureTestServices(s =>
        {
            s.ConfigureHttpClientDefaults(b => b.AddHttpMessageHandler(() => new OutboundGuardHandler(Outbound)));
            s.AddHttpClient(SupabaseSigningKeys.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new StubJwksHandler(() => tokens.JwksJson));
            if (time is not null) s.Replace(ServiceDescriptor.Singleton(time));
            services?.Invoke(s);
        });
    }

    public HttpClient ClientWithToken(string? token)
    {
        var client = CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }
}

/// <summary>A clock tests can move, safe to read from background workers.</summary>
public sealed class SocialTestClock(DateTimeOffset start) : TimeProvider
{
    private long _ticks = start.UtcTicks;

    public DateTimeOffset Now
    {
        get => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref _ticks, value.UtcTicks);
    }

    public override DateTimeOffset GetUtcNow() => Now;
}
