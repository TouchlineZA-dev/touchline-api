using System.Text.Json;
using Touchline.Api.Social.Services;

namespace Touchline.Api.Tests.Social.Api;

/// <summary>Every fan-facing language, link and mute refusal, word for word (the agreed wording, docs/api/errors.md).</summary>
public sealed class ModerationMessagesTests
{
    private static readonly DateTimeOffset Until = new(2026, 12, 4, 12, 5, 0, TimeSpan.Zero);

    public static TheoryData<string, string, string, string, bool, string?, int> Cases => new()
    {
        { "blocked_content", "blocked_content", "Post not published",
            "Touchline has zero tolerance for hate speech, slurs, threats or harassment. This wasn't posted, and your account is muted for 24 hours. Repeated breaks can lead to a permanent ban.",
            true, "2026-12-04T12:05:00Z", 400 },
        { "keep_it_clean", "keep_it_clean", "Keep it clean",
            "Touchline is a clean space for every fan. Your post has language we don't allow, so please edit it and try again.", false, null, 400 },
        { "keep_it_clean_cooldown", "keep_it_clean_cooldown", "Take a breather",
            "You've tried to post blocked language a few times. You can post again in 15 minutes.", false, "2026-12-04T12:05:00Z", 400 },
        { "muted", "muted", "You're muted",
            "You broke Touchline's community rules, so you can't post or chat until 14:05 on 4 December (SAST). You can still read and follow matches.",
            false, "2026-12-04T12:05:00Z", 403 },
        { "link_not_allowed", "link_not_allowed", "Link not allowed", "Links are only allowed to trusted football and news sites.", false, null, 400 },
    };

    private static ModerationProblem Make(string which) => which switch
    {
        "blocked_content" => ModerationMessages.Blocked(Until),
        "keep_it_clean" => ModerationMessages.KeepClean(),
        "keep_it_clean_cooldown" => ModerationMessages.Cooldown(Until),
        "muted" => ModerationMessages.MutedUntil(Until),
        _ => ModerationMessages.LinkNotAllowedProblem(),
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Each_code_has_the_exact_title_message_strike_and_mutedUntil(string which, string code, string title, string message, bool strike,
        string? mutedUntil, int status)
    {
        var p = Make(which);
        Assert.Equal(status, p.Status);
        Assert.Equal(code, p.Code);

        // The hub's error body.
        var hub = JsonDocument.Parse(p.ToJson()).RootElement;
        Assert.Equal(["code", "title", "message", "strike", "mutedUntil"], hub.EnumerateObject().Select(x => x.Name));
        Assert.Equal(code, hub.GetProperty("code").GetString());
        Assert.Equal(title, hub.GetProperty("title").GetString());
        Assert.Equal(message, hub.GetProperty("message").GetString());
        Assert.Equal(strike, hub.GetProperty("strike").GetBoolean());
        Assert.Equal(mutedUntil, hub.GetProperty("mutedUntil").ValueKind == JsonValueKind.Null ? null : hub.GetProperty("mutedUntil").GetString());

        // The REST problem details carry the same fields.
        var details = ApiProblemHandler.ToProblemDetails(p);
        Assert.Equal(title, details.Title);
        Assert.Equal(code, details.Extensions["code"]);
        Assert.Equal(message, details.Extensions["message"]);
        Assert.Equal(strike, details.Extensions["strike"]);
        Assert.Equal(mutedUntil, details.Extensions["mutedUntil"]);
    }
}
