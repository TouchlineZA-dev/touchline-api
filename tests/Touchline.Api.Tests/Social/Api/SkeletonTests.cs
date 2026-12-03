using Touchline.Api.Tests.Auth;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Touchline.Api.Social;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Api;

/// <summary>Health, token checks and startup validation. None of these need a database.</summary>
public sealed class SkeletonTests : IDisposable
{
    private readonly TestTokens _tokens = new();
    private readonly SocialApiFactory _api;

    public SkeletonTests() => _api = new SocialApiFactory(SocialApiFactory.NoDatabase, _tokens);

    public void Dispose() => _api.Dispose();

    private static async Task<JsonElement> Json(HttpResponseMessage r) => await r.Content.ReadFromJsonAsync<JsonElement>();

    [Fact]
    public async Task Liveness_is_200_without_a_database()
    {
        var response = await _api.CreateClient().GetAsync("/api/v1/social/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", (await Json(response)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Health_is_503_when_the_database_is_unreachable()
    {
        var response = await _api.CreateClient().GetAsync("/api/v1/social/health");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("unavailable", body.GetProperty("status").GetString());
        Assert.Equal("unreachable", body.GetProperty("database").GetString());
    }

    [Fact]
    public async Task No_token_is_401_token_missing()
    {
        var response = await _api.CreateClient().GetAsync("/api/v1/social/me");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("token_missing", body.GetProperty("code").GetString());
        Assert.Equal("sign_in", body.GetProperty("retry").GetString());
    }

    [Fact]
    public async Task Expired_token_is_401_token_expired()
    {
        var token = _tokens.Create(Guid.NewGuid(), "fan@example.invalid", expires: DateTime.UtcNow.AddMinutes(-10));
        var response = await _api.ClientWithToken(token).GetAsync("/api/v1/social/me");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var body = await Json(response);
        Assert.Equal("token_expired", body.GetProperty("code").GetString());
        Assert.Equal("refresh", body.GetProperty("retry").GetString());
    }

    [Theory]
    [InlineData("other-project")]
    [InlineData("wrong-audience")]
    [InlineData("wrong-key")]
    [InlineData("garbage")]
    public async Task Bad_tokens_are_401_token_invalid(string kind)
    {
        var sub = Guid.NewGuid();
        var token = kind switch
        {
            "other-project" => _tokens.Create(sub, null, issuer: TestTokens.OtherProjectIssuer),
            "wrong-audience" => _tokens.Create(sub, null, audience: "anon"),
            "wrong-key" => _tokens.Create(sub, null, signWith: TestTokens.NewKey("test-key-1")),
            _ => "not.a.token",
        };
        var response = await _api.ClientWithToken(token).GetAsync("/api/v1/social/me");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("token_invalid", (await Json(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Only_the_supabase_jwks_endpoint_is_ever_called()
    {
        var token = _tokens.Create(Guid.NewGuid(), null);
        await _api.ClientWithToken(token).GetAsync("/api/v1/social/me");
        Assert.Empty(_api.Outbound.Refused);
        Assert.NotEmpty(_api.Outbound.Allowed);
    }

    [Fact]
    public async Task Oversized_body_is_413()
    {
        var content = new StringContent(new string('x', 70_000));
        var response = await _api.CreateClient().PostAsync("/api/v1/social/health", content);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("request_too_large", (await Json(response)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Access_token_in_the_query_string_is_ignored_outside_hubs()
    {
        var token = _tokens.Create(Guid.NewGuid(), null);
        var response = await _api.CreateClient().GetAsync($"/api/v1/social/me?access_token={token}");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("token_missing", (await Json(response)).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(null, 8080)]
    [InlineData("", 8080)]
    [InlineData("abc", 8080)]
    [InlineData("0", 8080)]
    [InlineData("70000", 8080)]
    [InlineData("3000", 3000)]
    public void Listen_port_is_PORT_or_8080(string? port, int expected) => Assert.Equal(expected, ListenPort.From(port));

    [Fact]
    public void DotEnv_parses_sections_quotes_and_comments()
    {
        var values = DotEnv.Parse(["# comment", "ConnectionStrings__Social=\"Host=x;Port=1\"", "export Supabase__Url='https://a.supabase.co'", "broken"]);
        Assert.Equal("Host=x;Port=1", values["ConnectionStrings:Social"]);
        Assert.Equal("https://a.supabase.co", values["Supabase:Url"]);
        Assert.Equal(2, values.Count);
    }
}

public sealed class SocialStartupValidationTests
{
    private const string SafeConnection = "Host=db.example;Port=6543;Database=postgres;Username=social_api_user.ref;Password=x;SSL Mode=Require";
    // Throwaway keys made for this test run.
    private static readonly string Pem = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKeyPem();
    private static readonly string Key32 = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    private static IConfiguration Config(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static Dictionary<string, string?> Safe() => new()
    {
        ["ConnectionStrings:Social"] = SafeConnection,
        ["Supabase:Url"] = "https://ref.supabase.co",
        ["Cors:AllowedOrigins:0"] = "https://app.example.com",
        ["Social:Integrity:SigningKeys:0:Id"] = "k1",
        ["Social:Integrity:SigningKeys:0:PrivateKeyPem"] = Pem,
        ["Social:Integrity:EncryptionKeys:0:Id"] = "e1",
        ["Social:Integrity:EncryptionKeys:0:Key"] = Key32,
        ["Social:Integrity:LookupKey"] = Key32,
    };

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    [Fact]
    public void Safe_production_config_has_no_problems() => Assert.Empty(SocialStartupValidation.Problems(Config(Safe()), new Env("Production")));

    [Theory]
    [InlineData("ConnectionStrings:Social", null, "ConnectionStrings:Social is not set")]
    [InlineData("ConnectionStrings:Social", "Host=db;Username=social_api_user;Password=x", "SSL Mode=Require")]
    [InlineData("ConnectionStrings:Social", "Host=db;Username=postgres;Password=x;SSL Mode=Require", "social_api_user")]
    [InlineData("ConnectionStrings:Social", "Host=db;Username=app_api_user.ref;Password=x;SSL Mode=Require", "social_api_user")]
    [InlineData("Supabase:Url", null, "Supabase:Url")]
    [InlineData("Supabase:Url", "http://ref.supabase.co", "Supabase:Url")]
    [InlineData("Cors:AllowedOrigins:0", null, "Cors:AllowedOrigins")]
    [InlineData("Cors:AllowedOrigins:0", "*", "Cors:AllowedOrigins")]
    [InlineData("Social:Integrity:SigningKeys:0:PrivateKeyPem", null, "Social:Integrity:SigningKeys")]
    [InlineData("Social:Integrity:SigningKeys:0:PrivateKeyPem", "-----BEGIN PRIVATE KEY-----\nnot a key\n-----END PRIVATE KEY-----", "isn't a valid ECDSA PEM key")]
    [InlineData("Social:Integrity:EncryptionKeys:0:Key", "c2hvcnQ=", "must be 32 bytes")]
    [InlineData("Social:Integrity:EncryptionKeys:0:Key", null, "no encryption key")]
    [InlineData("Social:Integrity:LookupKey", null, "LookupKey is not set")]
    public void Unsafe_production_config_is_refused(string key, string? value, string expected)
    {
        var values = Safe();
        values[key] = value;
        var env = new Env("Production");
        var problems = SocialStartupValidation.Problems(Config(values), env);
        Assert.Contains(problems, p => p.Contains(expected, StringComparison.Ordinal));
        var ex = Assert.Throws<InvalidOperationException>(() => SocialStartupValidation.ThrowIfInvalid(Config(values), env));
        Assert.StartsWith("Refusing to start in Production", ex.Message);
    }

    [Fact]
    public void Problems_never_include_the_secret_values()
    {
        var values = Safe();
        values["ConnectionStrings:Social"] = "Host=db;Username=postgres;Password=super-secret-value";
        var all = string.Join(" ", SocialStartupValidation.Problems(Config(values), new Env("Staging")));
        Assert.DoesNotContain("super-secret-value", all);
    }

    [Fact]
    public void Development_and_testing_start_without_hosting_settings()
    {
        SocialStartupValidation.ThrowIfInvalid(Config([]), new Env("Development"));
        SocialStartupValidation.ThrowIfInvalid(Config([]), new Env("Testing"));
    }

    [Fact]
    public void The_api_refuses_to_start_in_production_with_unsafe_settings()
    {
        // No SSL, no CORS origins, no signing keys: Program.cs must refuse to build the host.
        using var api = new SocialApiFactory(SocialApiFactory.NoDatabase, new TestTokens(), environment: "Production");
        var ex = Assert.ThrowsAny<Exception>(() => api.CreateClient());
        Assert.Contains("Refusing to start in Production", ex.GetBaseException().Message);
    }
}
