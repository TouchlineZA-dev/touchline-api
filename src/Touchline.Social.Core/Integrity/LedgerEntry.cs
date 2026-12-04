namespace Touchline.Social.Core.Integrity;

/// <summary>
/// One link in a hash chain (a row of social.ledger). The entry hash covers the record's content hash and the
/// previous entry's hash, so changing or removing any earlier record breaks every link after it.
/// </summary>
public sealed record LedgerEntry(
    string Chain,
    string RecordType,
    long RecordId,
    byte[] ContentHash,
    byte[] PrevHash,
    DateTimeOffset CreatedAt)
{
    public byte[] ComputeEntryHash() =>
        new CanonicalRecord("ledger_entry")
            .Add("chain", Chain)
            .Add("record_type", RecordType)
            .Add("record_id", RecordId)
            .Add("content_hash", Hashing.ToHex(ContentHash))
            .Add("prev_hash", Hashing.ToHex(PrevHash))
            .Add("created_at", CreatedAt)
            .Hash();
}

/// <summary>Chain names: one per thread and per room, plus "threads" (thread openings) and "mod" (moderation).</summary>
public static class Chains
{
    public const string Threads = "threads";
    public const string Moderation = "mod";

    public static string Thread(long threadId) => $"thread:{threadId}";

    public static string Room(long roomId) => $"room:{roomId}";

    /// <summary>A fixture's win-prediction picks and its kickoff snapshot (migration 022).</summary>
    public static string Picks(int fixtureId) => $"picks:{fixtureId}";

    /// <summary>A fixture's Man of the Match votes and result (023).</summary>
    public static string Awards(int fixtureId) => $"awards:{fixtureId}";

    /// <summary>A gameweek's Man of the Weekend votes and result (023).</summary>
    public static string Motw(int gameweekId) => $"motw:{gameweekId}";
}

/// <summary>The record_type values in social.ledger.</summary>
public static class RecordTypes
{
    public const string Thread = "thread";
    public const string Post = "post";
    public const string PostRevision = "post_revision";
    public const string Call = "call";
    public const string CallVote = "call_vote";
    public const string RoomMessage = "room_message";
    public const string ModAction = "mod_action";
    public const string CallResolution = "call_resolution";
    public const string AuthorRemove = "author_remove";
    public const string MatchPick = "match_pick";
    public const string PickSnapshot = "pick_snapshot";
    public const string PickSwitch = "pick_switch";
    public const string HalftimeSnapshot = "halftime_snapshot";
    public const string MotmVote = "motm_vote";
    public const string MotmResult = "motm_result";
    public const string MotwVote = "motw_vote";
    public const string MotwResult = "motw_result";

    /// <summary>The record types migration 023 adds.</summary>
    public static readonly IReadOnlySet<string> HalftimeAwards = new HashSet<string> { PickSwitch, HalftimeSnapshot, MotmVote, MotmResult, MotwVote, MotwResult };

    public static readonly IReadOnlySet<string> All = new HashSet<string>
    {
        Thread, Post, PostRevision, Call, CallVote, RoomMessage, ModAction, CallResolution, AuthorRemove, MatchPick, PickSnapshot,
        PickSwitch, HalftimeSnapshot, MotmVote, MotmResult, MotwVote, MotwResult,
    };
}
