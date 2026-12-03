using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Touchline.Api.Social.Services;

/// <summary>
/// A language or link refusal (or a mute): an <see cref="ApiProblem"/> that also carries the fan-facing title and message,
/// whether it was a strike, and when posting opens again. REST answers with these fields in the problem details; the hub
/// sends <see cref="ToJson"/> as its error message. Never contains the matched word, phrase, list name or rule.
/// </summary>
public sealed class ModerationProblem(int status, string code, string title, string message, bool strike, DateTimeOffset? mutedUntil)
    : ApiProblem(status, code, title, message)
{
    public string FanMessage { get; } = message;
    public bool Strike { get; } = strike;
    public DateTimeOffset? MutedUntil { get; } = mutedUntil;

    /// <summary>mutedUntil as ISO-8601 UTC ("2026-12-03T14:05:00Z"), or null.</summary>
    public string? MutedUntilText => MutedUntil?.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The body every client sees: { code, title, message, strike, mutedUntil }.</summary>
    public ModerationBody Body => new(Code, Title, FanMessage, Strike, MutedUntilText);

    public string ToJson() => JsonSerializer.Serialize(Body, ModerationBody.Json);
}

public sealed record ModerationBody(string Code, string Title, string Message, bool Strike, string? MutedUntil)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}

/// <summary>
/// Every fan-facing language, link and mute refusal, worded in one place (docs/api/errors.md). The wording is agreed
/// with the team: change it here only.
/// </summary>
public static class ModerationMessages
{
    public const string BlockedContent = "blocked_content";
    public const string KeepItClean = "keep_it_clean";
    public const string KeepItCleanCooldown = "keep_it_clean_cooldown";
    public const string Muted = "muted";
    public const string LinkNotAllowed = "link_not_allowed";

    /// <summary>Hate speech, slurs, threats or harassment (or an adult link): not posted, and a 24-hour mute.</summary>
    public static ModerationProblem Blocked(DateTimeOffset mutedUntil) => new(StatusCodes.Status400BadRequest, BlockedContent,
        "Post not published",
        "Touchline has zero tolerance for hate speech, slurs, threats or harassment. This wasn't posted, and your account is muted for 24 hours. Repeated breaks can lead to a permanent ban.",
        strike: true, mutedUntil);

    /// <summary>Swearing: not posted, no strike.</summary>
    public static ModerationProblem KeepClean() => new(StatusCodes.Status400BadRequest, KeepItClean,
        "Keep it clean",
        "Touchline is a clean space for every fan. Your post has language we don't allow, so please edit it and try again.",
        strike: false, mutedUntil: null);

    /// <summary>Too many swearing refusals in an hour: a 15-minute cooldown.</summary>
    public static ModerationProblem Cooldown(DateTimeOffset until) => new(StatusCodes.Status400BadRequest, KeepItCleanCooldown,
        "Take a breather",
        "You've tried to post blocked language a few times. You can post again in 15 minutes.",
        strike: false, until);

    /// <summary>A write while muted.</summary>
    public static ModerationProblem MutedUntil(DateTimeOffset until) => new(StatusCodes.Status403Forbidden, Muted,
        "You're muted",
        $"You broke Touchline's community rules, so you can't post or chat until {FanTime(until)}. You can still read and follow matches.",
        strike: false, until);

    /// <summary>A link to a site that isn't on the trusted list.</summary>
    public static ModerationProblem LinkNotAllowedProblem() => new(StatusCodes.Status400BadRequest, LinkNotAllowed,
        "Link not allowed",
        "Links are only allowed to trusted football and news sites.",
        strike: false, mutedUntil: null);

    /// <summary>The {time} in the muted message: South African time, e.g. "14:05 on 4 December (SAST)". mutedUntil carries the exact instant.</summary>
    public static string FanTime(DateTimeOffset until)
    {
        var sast = until.ToOffset(TimeSpan.FromHours(2));
        return sast.ToString("HH:mm 'on' d MMMM", CultureInfo.InvariantCulture) + " (SAST)";
    }
}
