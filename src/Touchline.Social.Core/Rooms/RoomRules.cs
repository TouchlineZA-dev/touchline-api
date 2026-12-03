using System.Security.Cryptography;

namespace Touchline.Social.Core.Rooms;

public enum RoomPhase
{
    /// <summary>Too early: the room exists but chat hasn't opened.</summary>
    NotOpen,
    Open,
    /// <summary>Read-only: history stays visible, nobody can send.</summary>
    Closed,
}

public static class RoomRules
{
    /// <summary>
    /// Reactions are ephemeral bursts (not stored, not signed): a fixed set of keys the app maps to emoji, so
    /// nobody can send arbitrary text through the reaction channel.
    /// </summary>
    public static readonly IReadOnlySet<string> Reactions = new HashSet<string>(StringComparer.Ordinal)
    {
        "fire", "goal", "clap", "shock", "laugh", "angry", "sad", "var", "red_card", "save",
    };

    /// <summary>Invite codes: 8 characters from an alphabet without look-alikes (no I, O, 0 or 1).</summary>
    public const string InviteAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    public static string NewInviteCode() =>
        new(Enumerable.Range(0, 8).Select(_ => InviteAlphabet[RandomNumberGenerator.GetInt32(InviteAlphabet.Length)]).ToArray());

    public static bool IsInviteCode(string? code) =>
        code is { Length: 8 } && code.All(InviteAlphabet.Contains);

    /// <summary>
    /// Chat is open from <see cref="SocialRules.RoomOpensHoursBefore"/> before kickoff until
    /// <see cref="SocialRules.RoomClosesHoursAfterKickoff"/> after it. A fixture with no kickoff time isn't open.
    /// </summary>
    public static RoomPhase PhaseAt(DateTimeOffset? kickoff, DateTimeOffset now, SocialRules rules)
    {
        if (kickoff is null) return RoomPhase.NotOpen;
        if (now < kickoff.Value.AddHours(-rules.RoomOpensHoursBefore)) return RoomPhase.NotOpen;
        if (now > kickoff.Value.AddHours(rules.RoomClosesHoursAfterKickoff)) return RoomPhase.Closed;
        return RoomPhase.Open;
    }
}
