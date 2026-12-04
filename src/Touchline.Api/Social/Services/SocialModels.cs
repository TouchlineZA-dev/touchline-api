using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>A page of results. HasMore is true when another page exists.</summary>
public sealed record Paged<T>(IReadOnlyList<T> Items, int Page, int PageSize, bool HasMore);

public static class Paging
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 50;

    /// <summary>Pages beyond this are clamped, so the offset can't overflow into a negative number (review L3).</summary>
    public const int MaxPage = 10_000;

    /// <summary>1-based page and a size clamped to 1..max. Returns the SQL offset and the LIMIT (size + 1, to detect more).</summary>
    public static (int Page, int Size, int Offset, int Fetch) Of(int? page, int? pageSize, int max = MaxPageSize)
    {
        var p = Math.Clamp(page ?? 1, 1, MaxPage);
        var s = Math.Clamp(pageSize ?? DefaultPageSize, 1, max);
        return (p, s, (p - 1) * s, s + 1);
    }

    public static Paged<T> Make<T>(List<T> rows, int page, int size) =>
        new(rows.Take(size).ToList(), page, size, rows.Count > size);
}

public sealed record AuthorView(int UserId, string Username);

/// <summary>What the app needs to link a record to its verification (GET /integrity/records/{type}/{id}).</summary>
public sealed record IntegrityView(string ContentHash, string KeyId, long LedgerSeq)
{
    public static IntegrityView From(byte[] contentHash, string keyId, long ledgerSeq) => new(Hashing.ToHex(contentHash), keyId, ledgerSeq);
}

/// <summary>A thread. Hidden threads keep their id and shape; title and creator are withheld.</summary>
public sealed record ThreadView(long Id, string Kind, string? Title, int? FixtureId, int? TeamId, int? PlayerId, AuthorView? CreatedBy,
    DateTimeOffset CreatedAt, int PostCount, DateTimeOffset? LastPostAt, bool IsHidden, IntegrityView Integrity)
{
    /// <summary>The background verifier checked this record: true, false (failed and hidden), or null (not checked yet).</summary>
    public bool? Verified { get; init; }
}

/// <summary>
/// A post (a take or a Call's post). Body is the latest revision's text; EditedAt and RevisionCount say whether it
/// was edited. A hidden post is a placeholder: IsHidden = true, no body, no author, so threads keep their shape.
/// </summary>
public sealed record PostView(long Id, long ThreadId, long? ParentId, string Kind, string? Body, AuthorView? Author, DateTimeOffset CreatedAt,
    DateTimeOffset? EditedAt, int RevisionCount, int Upvotes, int ReplyCount, bool IsHidden, bool? UpvotedByMe, IntegrityView Integrity)
{
    /// <summary>The Call this post carries (kind "call"); null for takes.</summary>
    public CallView? Call { get; init; }

    /// <summary>
    /// The author removed it (a signed author_remove record). Body is null for everyone, moderators included; the row,
    /// its hash and its ledger entry stay, so it can still be verified. Apps show "Removed by the author".
    /// </summary>
    public bool Removed { get; init; }

    /// <summary>
    /// The caller has blocked this author. The content is still returned, so the app can collapse it ("Hidden: you blocked
    /// this fan") with a show option. Only the blocker ever sees this flag.
    /// </summary>
    public bool BlockedAuthor { get; init; }

    /// <summary>The background verifier checked this record: true, false (failed and hidden), or null (not checked yet).</summary>
    public bool? Verified { get; init; }
}

/// <summary>One version of a post: revision 0 is the original.</summary>
public sealed record RevisionView(int RevisionNo, string? Body, DateTimeOffset CreatedAt, bool IsHidden, string RecordType, long RecordId, IntegrityView Integrity);

public sealed record VoteResult(long PostId, int Upvotes, bool UpvotedByMe);

/// <summary>A Call as returned with its post or on its own (Sprint 5).</summary>
public sealed record CallView(long Id, long PostId, long ThreadId, int FixtureId, AuthorView? Author, string Template, IReadOnlyDictionary<string, string> Params,
    string Description, int Confidence, string? Reasoning, DateTimeOffset LocksAt, DateTimeOffset CreatedAt, string Status, string? OutcomeDetail,
    DateTimeOffset? ResolvedAt, decimal? Points, int AgreeCount, int DisagreeCount, string? MyVote, bool IsHidden, IntegrityView Integrity)
{
    /// <summary>Votes left out at resolution because they were cast at or after the real kickoff (M2).</summary>
    public int? LateVotes { get; init; }

    /// <summary>Votes left out at resolution because their record didn't verify (M3).</summary>
    public int? InvalidVotes { get; init; }

    /// <summary>The background verifier checked this Call's record: true, false, or null (not checked yet).</summary>
    public bool? Verified { get; init; }

    /// <summary>The caller has blocked this Call's author (the app collapses it with a show option).</summary>
    public bool BlockedAuthor { get; init; }
}
