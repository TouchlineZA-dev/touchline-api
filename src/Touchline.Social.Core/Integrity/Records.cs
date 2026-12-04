namespace Touchline.Social.Core.Integrity;

/// <summary>
/// The canonical form of every published record. The same function builds the bytes when a record is
/// signed and when it is verified later from the database row, so the two can never drift apart.
/// Only what the author published is included: flags such as is_hidden and counters such as upvotes are
/// not, because hiding a post or counting votes doesn't change what was written.
/// </summary>
public static class Records
{
    public static CanonicalRecord Thread(long id, string kind, string title, int? fixtureId, int? teamId, int? playerId,
        int? createdBy, DateTimeOffset createdAt) =>
        new CanonicalRecord(RecordTypes.Thread)
            .Add("id", id)
            .Add("kind", kind)
            .Add("title", title)
            .Add("fixture_id", fixtureId)
            .Add("team_id", teamId)
            .Add("player_id", playerId)
            .Add("created_by", createdBy)
            .Add("created_at", createdAt);

    public static CanonicalRecord Post(long id, long threadId, long? parentId, int authorId, string kind, string body,
        DateTimeOffset createdAt) =>
        new CanonicalRecord(RecordTypes.Post)
            .Add("id", id)
            .Add("thread_id", threadId)
            .Add("parent_id", parentId)
            .Add("author_id", authorId)
            .Add("kind", kind)
            .Add("body", body)
            .Add("created_at", createdAt);

    public static CanonicalRecord PostRevision(long id, long postId, int revisionNo, int authorId, string body,
        DateTimeOffset createdAt) =>
        new CanonicalRecord(RecordTypes.PostRevision)
            .Add("id", id)
            .Add("post_id", postId)
            .Add("revision_no", revisionNo)
            .Add("author_id", authorId)
            .Add("body", body)
            .Add("created_at", createdAt);

    public static CanonicalRecord Call(long id, long postId, int authorId, int fixtureId, string template,
        IReadOnlyDictionary<string, string> parameters, int confidence, DateTimeOffset locksAt, DateTimeOffset createdAt) =>
        new CanonicalRecord(RecordTypes.Call)
            .Add("id", id)
            .Add("post_id", postId)
            .Add("author_id", authorId)
            .Add("fixture_id", fixtureId)
            .Add("template", template)
            .Add("params", parameters)
            .Add("confidence", confidence)
            .Add("locks_at", locksAt)
            .Add("created_at", createdAt);

    public static CanonicalRecord CallVote(long id, long callId, int userId, string side, DateTimeOffset createdAt) =>
        new CanonicalRecord(RecordTypes.CallVote)
            .Add("id", id)
            .Add("call_id", callId)
            .Add("user_id", userId)
            .Add("side", side)
            .Add("created_at", createdAt);

    public static CanonicalRecord RoomMessage(long id, long roomId, int authorId, string body, DateTimeOffset createdAt) =>
        new CanonicalRecord(RecordTypes.RoomMessage)
            .Add("id", id)
            .Add("room_id", roomId)
            .Add("author_id", authorId)
            .Add("body", body)
            .Add("created_at", createdAt);

    /// <param name="moderatorId">Null only for the system's own integrity_hide actions (moderator_id=~).</param>
    public static CanonicalRecord ModAction(long id, int? moderatorId, string action, string targetType, long targetId,
        string reason, DateTimeOffset createdAt) =>
        new CanonicalRecord(RecordTypes.ModAction)
            .Add("id", id)
            .Add("moderator_id", moderatorId)
            .Add("action", action)
            .Add("target_type", targetType)
            .Add("target_id", targetId)
            .Add("reason", reason)
            .Add("created_at", createdAt);

    /// <summary>
    /// The outcome of a Call, signed into its thread's chain when it's resolved: the votes counted (and how many were
    /// left out as cast at or after the real kickoff, or as failing verification) and the points.
    /// </summary>
    public static CanonicalRecord CallResolution(long id, long callId, string status, string outcomeDetail, int agreeCount, int disagreeCount,
        int lateVotes, int invalidVotes, decimal points, DateTimeOffset createdAt) =>
        new CanonicalRecord(RecordTypes.CallResolution)
            .Add("id", id)
            .Add("call_id", callId)
            .Add("status", status)
            .Add("outcome_detail", outcomeDetail)
            .Add("agree_count", agreeCount)
            .Add("disagree_count", disagreeCount)
            .Add("late_votes", lateVotes)
            .Add("invalid_votes", invalidVotes)
            .Add("points", points.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))
            .Add("created_at", createdAt);

    /// <summary>
    /// An author removing their own post or room message (migration 022). Nothing is deleted or rewritten: the removed
    /// record keeps its row, hash and ledger entry; this record, signed into the same chain, makes readers show
    /// "Removed by the author" instead of the text.
    /// </summary>
    public static CanonicalRecord AuthorRemove(long id, string targetType, long targetId, int authorId, DateTimeOffset createdAt) =>
        new CanonicalRecord(RecordTypes.AuthorRemove)
            .Add("id", id)
            .Add("target_type", targetType)
            .Add("target_id", targetId)
            .Add("author_id", authorId)
            .Add("created_at", createdAt);

    /// <summary>A fan's win-prediction pick for a fixture (home, draw or away). The latest pick before kickoff counts.</summary>
    public static CanonicalRecord MatchPick(long id, int fixtureId, int userId, string pick, DateTimeOffset createdAt) =>
        new CanonicalRecord(RecordTypes.MatchPick)
            .Add("id", id)
            .Add("fixture_id", fixtureId)
            .Add("user_id", userId)
            .Add("pick", pick)
            .Add("created_at", createdAt);

    /// <summary>
    /// The picks frozen at kickoff: the counted home/draw/away split, all picks and counted picks, and each prediction
    /// source's shares (source name to "home/draw/away" with 4 decimals, sorted by name).
    /// </summary>
    public static CanonicalRecord PickSnapshot(long id, int fixtureId, int home, int draw, int away, int total, int countedTotal,
        IReadOnlyDictionary<string, string> sources, DateTimeOffset takenAt) =>
        new CanonicalRecord(RecordTypes.PickSnapshot)
            .Add("id", id)
            .Add("fixture_id", fixtureId)
            .Add("home", home)
            .Add("draw", draw)
            .Add("away", away)
            .Add("total", total)
            .Add("counted_total", countedTotal)
            .Add("sources", sources)
            .Add("taken_at", takenAt);
}
