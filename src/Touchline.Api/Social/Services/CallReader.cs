using System.Data.Common;
using System.Text.Json;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Users;
using Touchline.Social.Core.Calls;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>Reads Calls with their vote counts and the caller's vote (used by Calls and by thread post lists).</summary>
public sealed class CallReader(Db db, SchemaInfo schema)
{
    /// <summary>
    /// Everything a <see cref="CallView"/> needs. @me is the caller's user id or NULL.
    /// With migration 003 a Call counts as resolved only when its signed call_resolution record exists and the verifier
    /// hasn't flagged it (review M3); otherwise it reads as open, without points. Vote counts are live while open
    /// (leaving out votes the verifier flagged) and the counts stored with the resolution once resolved.
    /// A Call is hidden when its post or its thread is (review M1).
    /// </summary>
    public async Task<string> SelectAsync(CancellationToken ct)
    {
        var h = await schema.HardeningAsync(ct);
        var fanZone = await schema.FanZoneAsync(ct);
        var resolved = h
            ? $"(c.status <> 'open' AND cr.id IS NOT NULL AND NOT {IntegritySql.Failed(true, RecordTypes.CallResolution, "cr.id")})"
            : "(c.status <> 'open')";
        var voteFilter = h ? $"AND NOT {IntegritySql.Failed(true, RecordTypes.CallVote, "cv.id")}" : "";
        return $"""
            SELECT c.id, c.post_id, p.thread_id, c.fixture_id, c.author_id, u.username, c.template, c.params::text AS params, c.confidence,
                   p.body, (p.is_hidden OR t.is_hidden) AS any_hidden, c.locks_at, c.created_at,
                   CASE WHEN {resolved} THEN c.status ELSE 'open' END AS status,
                   CASE WHEN {resolved} THEN c.outcome_detail END AS outcome_detail,
                   CASE WHEN {resolved} THEN c.resolved_at END AS resolved_at,
                   CASE WHEN {resolved} THEN c.points END AS points,
                   CASE WHEN {resolved} THEN c.agree_count ELSE v.agree END AS agree,
                   CASE WHEN {resolved} THEN c.disagree_count ELSE v.disagree END AS disagree,
                   {(h ? $"CASE WHEN {resolved} THEN cr.late_votes END" : "NULL::integer")} AS late_votes,
                   {(h ? $"CASE WHEN {resolved} THEN cr.invalid_votes END" : "NULL::integer")} AS invalid_votes,
                   (SELECT mv.side FROM social.call_votes mv WHERE mv.call_id = c.id AND mv.user_id = @me::integer) AS my_vote,
                   c.content_hash, c.key_id, c.ledger_seq, {FanZoneSql.BlockedByMe(fanZone, "c.author_id")} AS blocked_author,
                   {IntegritySql.Verified(h, RecordTypes.Call, "c.id", "c.ledger_seq", "'thread:' || p.thread_id")} AS verified,
                   COALESCE(hm.name, 'Home') AS home_name, COALESCE(aw.name, 'Away') AS away_name
            FROM social.calls c
            JOIN social.posts p ON p.id = c.post_id
            JOIN social.threads t ON t.id = p.thread_id
            JOIN app.users u ON u.id = c.author_id
            {(h ? "LEFT JOIN social.call_resolutions cr ON cr.id = c.resolution_id" : "")}
            LEFT JOIN football.fixtures f ON f.id = c.fixture_id
            LEFT JOIN football.teams hm ON hm.id = f.home_team_id
            LEFT JOIN football.teams aw ON aw.id = f.away_team_id
            LEFT JOIN LATERAL (
                SELECT count(*) FILTER (WHERE cv.side = 'agree')::int AS agree, count(*) FILTER (WHERE cv.side = 'disagree')::int AS disagree
                FROM social.call_votes cv WHERE cv.call_id = c.id {voteFilter}
            ) v ON true
            """;
    }

    public static IReadOnlyDictionary<string, string> ParseParams(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>();

    /// <summary>Parameters as stored: a JSON object of strings, keys sorted (jsonb sorts them anyway).</summary>
    public static string SerializeParams(IReadOnlyDictionary<string, string> p) =>
        JsonSerializer.Serialize(p.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value));

    public static Func<DbDataReader, CallView> Mapper(Viewer viewer) => r =>
    {
        var hidden = r.Get<bool>("any_hidden");
        var withheld = hidden && !viewer.IsModerator;
        var template = r.Get<string>("template");
        var parameters = ParseParams(r.Get<string>("params"));
        var description = CallTemplates.Describe(template, parameters, r.Get<string>("home_name"), r.Get<string>("away_name"));
        var body = r.Get<string>("body");
        return new CallView(r.Get<long>("id"), r.Get<long>("post_id"), r.Get<long>("thread_id"), r.Get<int>("fixture_id"),
            withheld ? null : new AuthorView(r.Get<int>("author_id"), r.Get<string>("username")),
            template, parameters, description, r.Get<short>("confidence"),
            withheld || body == description ? null : body,
            r.Get<DateTimeOffset>("locks_at"), r.Get<DateTimeOffset>("created_at"), r.Get<string>("status"), r.Get<string?>("outcome_detail"),
            r.Opt<DateTimeOffset>("resolved_at"), r.Opt<decimal>("points"), r.Opt<int>("agree") ?? 0, r.Opt<int>("disagree") ?? 0, r.Get<string?>("my_vote"), hidden,
            IntegrityView.From(r.Get<byte[]>("content_hash"), r.Get<string>("key_id"), r.Get<long>("ledger_seq")))
        {
            LateVotes = r.Opt<int>("late_votes"),
            InvalidVotes = r.Opt<int>("invalid_votes"),
            Verified = r.Opt<bool>("verified"),
            BlockedAuthor = r.Get<bool>("blocked_author"),
        };
    };

    public async Task<CallView?> GetAsync(long id, Viewer viewer, CancellationToken ct) =>
        await db.SingleAsync($"{await SelectAsync(ct)} WHERE c.id = @id", new { id, me = viewer.Id }, Mapper(viewer), ct);

    /// <summary>The Calls carried by these posts, by post id.</summary>
    public async Task<IReadOnlyDictionary<long, CallView>> ForPostsAsync(IReadOnlyCollection<long> postIds, Viewer viewer, CancellationToken ct)
    {
        if (postIds.Count == 0) return new Dictionary<long, CallView>();
        var rows = await db.QueryAsync($"{await SelectAsync(ct)} WHERE c.post_id = ANY(@ids)", new { ids = postIds.ToArray(), me = viewer.Id }, Mapper(viewer), ct);
        return rows.ToDictionary(c => c.PostId);
    }

    /// <summary>Attaches each "call" post's Call (PostView.Call).</summary>
    public async Task<List<PostView>> AttachAsync(List<PostView> posts, Viewer viewer, CancellationToken ct)
    {
        var callPosts = posts.Where(p => p.Kind == "call").Select(p => p.Id).ToList();
        if (callPosts.Count == 0) return posts;
        var calls = await ForPostsAsync(callPosts, viewer, ct);
        return posts.Select(p => calls.TryGetValue(p.Id, out var c) ? p with { Call = c } : p).ToList();
    }
}
