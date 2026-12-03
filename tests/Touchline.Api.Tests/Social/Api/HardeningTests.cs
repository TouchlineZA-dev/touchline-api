using Touchline.Api.Tests.Auth;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Touchline.Api.Social;
using Touchline.Api.Social.Services;
using Touchline.Social.Core;
using Touchline.Social.Core.Calls;
using Touchline.Social.Core.Football;
using Touchline.Social.Core.Moderation;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Api;

/// <summary>
/// Sprint 8 regression tests that need no database, one or more per review finding (docs/audits/review-2026-11-28.md).
/// Each fails on the code before the fix.
/// </summary>
public sealed class HardeningTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    // ---- I2: text cleaning -------------------------------------------------------------------------------

    [Fact]
    public void I2_cleaned_text_is_NFC_even_after_dropping_format_characters()
    {
        // e + ZERO WIDTH JOINER + combining acute: NFC first can't compose across the ZWJ; dropping it must re-normalise.
        var cleaned = TextRules.Clean("caf" + "e‍́");
        Assert.Equal("café", cleaned);
        Assert.True(cleaned.IsNormalized(NormalizationForm.FormC));
    }

    [Fact]
    public void I2_unicode_line_and_paragraph_separators_are_line_breaks()
    {
        Assert.Equal("one two", TextRules.CleanLine("one\u2028two"));
        Assert.Equal("one\ntwo", TextRules.Clean("one\u2029two"));
    }

    [Fact]
    public void I2_truncation_never_splits_a_surrogate_pair()
    {
        var text = "Goal " + "⚽" + "\U0001F525";   // fire emoji is a surrogate pair
        var cut = TextRules.Truncate(text, text.Length - 1);
        Assert.False(char.IsHighSurrogate(cut[^1]));
        Assert.Equal(text, TextRules.Truncate(text, 100));
    }

    // ---- L3: inputs that used to give 500 -------------------------------------------------------------------

    [Fact]
    public void L3_huge_page_numbers_never_give_a_negative_offset()
    {
        var (_, _, offset, _) = Paging.Of(50_000_000, 50);
        Assert.True(offset >= 0);
        var (page, _, _, _) = Paging.Of(int.MaxValue, 50);
        Assert.True(page <= Paging.MaxPage);
    }

    [Fact]
    public void L3_the_same_call_parameter_twice_is_a_clear_error_not_an_exception()
    {
        var (normalized, errors) = CallTemplates.Validate("match_result", new Dictionary<string, string> { ["pick"] = "home", ["PICK"] = "away" });
        Assert.Null(normalized);
        Assert.Contains("'pick' was given more than once.", errors);
    }

    // ---- L8: startup validation ---------------------------------------------------------------------------

    [Theory]
    [InlineData("Prod")]
    [InlineData("Railway")]
    [InlineData("Production")]
    public void L8_every_environment_but_development_and_testing_is_validated(string environment)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([]).Build();
        var ex = Assert.Throws<InvalidOperationException>(() => SocialStartupValidation.ThrowIfInvalid(config, new Env(environment)));
        Assert.StartsWith($"Refusing to start in {environment}", ex.Message);
    }

    // ---- Rules the migration 003 triggers also hold ------------------------------------------------------

    [Theory]
    [InlineData("Development", "Social:BasePoints", "12", "Social:BasePoints must be 10")]
    [InlineData("Production", "Social:BasePoints", "9.5", "Social:BasePoints must be 10")]
    [InlineData("Staging", "Social:EditWindowMinutes", "30", "Social:EditWindowMinutes must be 15")]
    [InlineData("Development", "Social:EditWindowMinutes", "0", "Social:EditWindowMinutes must be 15")]
    public void Rules_that_differ_from_migration_003_refuse_to_start(string environment, string key, string value, string expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
        var ex = Assert.Throws<InvalidOperationException>(() => SocialStartupValidation.ThrowIfInvalid(config, new Env(environment)));
        Assert.StartsWith($"Refusing to start in {environment}", ex.Message);
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Rules_matching_migration_003_start_and_testing_may_change_them()
    {
        var matching = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Social:BasePoints"] = "10", ["Social:EditWindowMinutes"] = "15",
        }).Build();
        SocialStartupValidation.ThrowIfInvalid(matching, new Env("Development"));
        Assert.Empty(SocialStartupValidation.RuleProblems(matching));
        Assert.Empty(SocialStartupValidation.RuleProblems(new ConfigurationBuilder().Build()));   // the SocialRules defaults

        var changed = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Social:BasePoints"] = "20", ["Social:EditWindowMinutes"] = "0",
        }).Build();
        Assert.Equal(2, SocialStartupValidation.RuleProblems(changed).Count);
        SocialStartupValidation.ThrowIfInvalid(changed, new Env("Testing"));
    }

    [Fact]
    public void The_guard_values_match_the_social_rules_defaults_and_migration_019()
    {
        var rules = new SocialRules();
        Assert.Equal(SocialStartupValidation.MigrationBasePoints, rules.BasePoints);
        Assert.Equal(SocialStartupValidation.MigrationEditWindowMinutes, rules.EditWindowMinutes);
        var migration = File.ReadAllText(Path.Combine(TestDatabase.RepoRoot(), "docs", "migrations", "019_social_hardening.sql"));
        Assert.Contains("interval '16 minutes'", migration);   // 15 minutes plus a minute of clock slack
        Assert.Contains("round(10 * (1 + share)", migration);
    }

    // ---- L2: chunked bodies -------------------------------------------------------------------------------

    private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;   // no Content-Length: sent chunked
        }
    }

    [Fact]
    public async Task L2_a_chunked_body_over_the_limit_is_413()
    {
        using var api = new SocialApiFactory(SocialApiFactory.NoDatabase, new TestTokens());
        var content = new UnknownLengthContent(Encoding.UTF8.GetBytes("{\"title\":\"" + new string('x', 70_000) + "\"}"));
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        var response = await Http.Read(await api.CreateClient().PostAsync("/api/v1/social/threads", content));
        response.Expect(HttpStatusCode.RequestEntityTooLarge);
        Assert.Equal("request_too_large", response.Code);
    }

    [Fact]
    public async Task L2_a_small_chunked_body_still_reaches_the_route()
    {
        var tokens = new TestTokens();
        using var api = new SocialApiFactory(SocialApiFactory.NoDatabase, tokens);
        var content = new UnknownLengthContent("{}"u8.ToArray());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        var response = await Http.Read(await api.ClientWithToken(tokens.Create(Guid.NewGuid(), null)).PutAsync("/api/v1/social/posts/1/vote", content));
        response.Expect(HttpStatusCode.BadRequest);   // read and validated: "up" is required
        Assert.Equal("invalid_request", response.Code);
    }

    // ---- I4: CI pinning ------------------------------------------------------------------------------------

    [Fact]
    public void I4_ci_actions_are_pinned_to_commits_and_images_to_versions()
    {
        var ci = File.ReadAllLines(Path.Combine(TestDatabase.RepoRoot(), ".github", "workflows", "ci.yml"));
        var uses = ci.Where(l => l.TrimStart().StartsWith("- uses:", StringComparison.Ordinal) || l.TrimStart().StartsWith("uses:", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(uses);
        Assert.All(uses, l => Assert.Matches(@"uses:\s+[\w.-]+/[\w.-]+@[0-9a-f]{40}\b", l));
        Assert.DoesNotContain(ci, l => l.Contains(":latest", StringComparison.Ordinal));
    }

    // ---- M2: the effective lock ----------------------------------------------------------------------------

    [Fact]
    public void M2_the_effective_lock_is_the_earlier_of_the_stored_lock_and_the_current_kickoff()
    {
        var stored = new DateTimeOffset(2026, 11, 28, 15, 0, 0, TimeSpan.Zero);
        Assert.Equal(stored.AddHours(-2), CallService.EffectiveLock(stored, stored.AddHours(-2)));   // brought forward
        Assert.Equal(stored, CallService.EffectiveLock(stored, stored.AddHours(2)));                 // pushed back: the Call stays locked at its own time
        Assert.Equal(stored, CallService.EffectiveLock(stored, null));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData((short)1, true)]
    [InlineData((short)13, true)]
    [InlineData((short)16, true)]
    [InlineData((short)2, false)]
    [InlineData((short)3, false)]
    [InlineData((short)5, false)]
    [InlineData((short)10, false)]
    public void M2_only_not_started_states_take_calls(short? state, bool open) => Assert.Equal(open, MatchStates.IsNotStarted(state));

    // ---- L1: hub connections close when the token expires ---------------------------------------------------

    [Fact]
    public async Task L1_a_hub_connection_closes_when_its_token_expires()
    {
        var tokens = new TestTokens();
        using var api = new SocialApiFactory(SocialApiFactory.NoDatabase, tokens, settings: new Dictionary<string, string?> { ["Social:HubSessions:Enabled"] = "false" });
        var token = tokens.Create(Guid.NewGuid(), null, expires: DateTime.UtcNow.AddSeconds(4));
        var server = api.Server;
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, $"hubs/live?access_token={Uri.EscapeDataString(token)}"), o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (context, ct) => await server.CreateWebSocketClient().ConnectAsync(context.Uri, ct);
            })
            .Build();
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
        await connection.StartAsync();
        Assert.Equal(HubConnectionState.Connected, connection.State);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(HubConnectionState.Disconnected, connection.State);
        await connection.DisposeAsync();
    }
}
