using Touchline.Api.Tests.Auth;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Touchline.Api.Social.Workers;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Api;

/// <summary>
/// docs/api/openapi-v1-social.json is the OpenAPI document exported from the running app with Social:Enabled = true
/// (docs/api/openapi-v1.json, checked by Contract/OpenApiTests, is the default document with the module off). This fails
/// when the checked-in file is out of date, so the published contract always matches the code. To refresh both:
/// TOUCHLINE_UPDATE_OPENAPI=1 dotnet test --filter "OpenApiTests|ContractTests"
/// </summary>
public sealed class ContractTests
{
    private static readonly string FilePath = Path.Combine(TestDatabase.RepoRoot(), "docs", "api", "openapi-v1-social.json");

    private static async Task<JsonNode> LiveDocumentAsync(SocialApiFactory api) =>
        JsonNode.Parse(await api.CreateClient().GetStringAsync("/openapi/v1.json"))!;

    private static string Normalise(JsonNode node) =>
        node.ToJsonString(new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n";

    [Fact]
    public async Task The_checked_in_openapi_document_matches_the_code()
    {
        using var api = new SocialApiFactory(SocialApiFactory.NoDatabase, new TestTokens());
        var live = Normalise(await LiveDocumentAsync(api));
        if (Environment.GetEnvironmentVariable("TOUCHLINE_UPDATE_OPENAPI") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            await File.WriteAllTextAsync(FilePath, live);
        }
        Assert.True(File.Exists(FilePath), "docs/api/openapi-v1-social.json is missing. Run with TOUCHLINE_UPDATE_OPENAPI=1.");
        var stored = (await File.ReadAllTextAsync(FilePath)).Replace("\r\n", "\n");
        Assert.True(stored == live, "docs/api/openapi-v1-social.json is out of date. Regenerate it with TOUCHLINE_UPDATE_OPENAPI=1 and commit it.");
    }

    [Fact]
    public async Task Every_route_is_documented_with_the_error_contract()
    {
        using var api = new SocialApiFactory(SocialApiFactory.NoDatabase, new TestTokens());
        var paths = (await LiveDocumentAsync(api))["paths"]!.AsObject();
        var routes = api.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => "/" + e.RoutePattern.RawText!.Replace(":int", "").Replace(":long", ""))
            .Where(r => r.StartsWith("/api/v1/social/", StringComparison.Ordinal))
            .Distinct().ToList();
        Assert.True(routes.Count >= 40, $"only {routes.Count} routes found");
        Assert.All(routes, r => Assert.True(paths.ContainsKey(r), $"{r} is missing from the OpenAPI document"));

        var call = paths["/api/v1/social/calls"]!["post"]!["responses"]!.AsObject();
        foreach (var status in new[] { "400", "401", "403", "404", "409", "429", "503" }) Assert.True(call.ContainsKey(status), $"POST /calls lacks {status}");
        Assert.Equal("call_locked", call["409"]!["content"]!["application/problem+json"]!["example"]!["code"]!.GetValue<string>());
        Assert.False(paths["/api/v1/social/threads"]!["get"]!["responses"]!.AsObject().ContainsKey("401"), "public reads shouldn't document 401");
    }

    [Fact]
    public void Every_documented_route_appears_in_endpoints_md()
    {
        var doc = File.ReadAllText(Path.Combine(TestDatabase.RepoRoot(), "docs", "social", "endpoints.md"));
        var json = JsonNode.Parse(File.ReadAllText(FilePath))!["paths"]!.AsObject();
        foreach (var (path, ops) in json.Where(p => p.Key.StartsWith("/api/v1/social/", StringComparison.Ordinal)))
        {
            foreach (var (method, _) in ops!.AsObject())
            {
                Assert.True(doc.Contains($"`{method.ToUpperInvariant()} {path}`", StringComparison.Ordinal), $"docs/social/endpoints.md lacks `{method.ToUpperInvariant()} {path}`");
            }
        }
    }

    [Fact]
    public void Every_error_code_in_the_source_is_in_errors_md()
    {
        var root = TestDatabase.RepoRoot();
        var errors = File.ReadAllText(Path.Combine(root, "docs", "api", "errors.md"));
        var source = string.Join("\n", Directory.GetFiles(Path.Combine(root, "src", "Touchline.Api", "Social"), "*.cs", SearchOption.AllDirectories).Select(File.ReadAllText));
        var codes = System.Text.RegularExpressions.Regex.Matches(source, @"ApiProblem\.\w+\(""([a-z_]+)""|new ApiProblem\([^,]+, ""([a-z_]+)""|Code = ""([a-z_]+)""|\(""(token_[a-z]+)""")
            .Select(m => m.Groups.Cast<System.Text.RegularExpressions.Group>().Skip(1).First(g => g.Success).Value)
            .Concat(["token_missing", "token_expired", "token_invalid", "rate_limited", "request_too_large", "invalid_request"])
            .Distinct().ToList();
        Assert.True(codes.Count > 30, $"only {codes.Count} codes found");
        Assert.All(codes, c => Assert.True(errors.Contains($"`{c}`", StringComparison.Ordinal), $"docs/api/errors.md lacks `{c}`"));
    }
}

public sealed class CheckpointScheduleTests
{
    [Theory]
    [InlineData("2026-11-28T00:59:00Z", "2026-11-27T01:00:00Z")]   // 02:59 SAST: today's 03:00 hasn't come yet
    [InlineData("2026-11-28T01:00:00Z", "2026-11-28T01:00:00Z")]   // exactly 03:00 SAST
    [InlineData("2026-11-28T12:00:00Z", "2026-11-28T01:00:00Z")]   // 14:00 SAST
    [InlineData("2026-11-28T22:30:00Z", "2026-11-28T01:00:00Z")]   // 00:30 SAST on the 29th: the 29th's 03:00 hasn't come yet
    public void Last_due_is_the_latest_3am_SAST_at_or_before_now(string now, string expected)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var due = CheckpointWorker.LastDue(DateTimeOffset.Parse(now, culture), 3);
        Assert.Equal(DateTimeOffset.Parse(expected, culture), due);
        Assert.Equal(TimeSpan.Zero, due.Offset);
    }
}
