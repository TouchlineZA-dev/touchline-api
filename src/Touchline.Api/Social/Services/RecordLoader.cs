using Touchline.Api.Social.Data;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>A published row rebuilt as its canonical record, with what the row stores about its signature.</summary>
public sealed record LoadedRecord(CanonicalRecord Record, byte[] StoredContentHash, long LedgerSeq, DateTimeOffset CreatedAt);

/// <summary>
/// Rebuilds any published record's canonical form from its database row, with the same Records.* function used
/// when it was signed. Used by verification (GET /integrity/records/{type}/{id}).
/// </summary>
public sealed class RecordLoader(Db db)
{
    public async Task<LoadedRecord?> LoadAsync(string recordType, long id, CancellationToken ct) => recordType switch
    {
        RecordTypes.Thread => await db.SingleAsync(
            "SELECT id, kind, title, fixture_id, team_id, player_id, created_by, created_at, content_hash, ledger_seq FROM social.threads WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.Thread(r.Get<long>("id"), r.Get<string>("kind"), r.Get<string>("title"), r.Opt<int>("fixture_id"),
                r.Opt<int>("team_id"), r.Opt<int>("player_id"), r.Opt<int>("created_by"), r.Get<DateTimeOffset>("created_at")),
                r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.Post => await db.SingleAsync(
            "SELECT id, thread_id, parent_id, author_id, kind, body, created_at, content_hash, ledger_seq FROM social.posts WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.Post(r.Get<long>("id"), r.Get<long>("thread_id"), r.Opt<long>("parent_id"), r.Get<int>("author_id"),
                r.Get<string>("kind"), r.Get<string>("body"), r.Get<DateTimeOffset>("created_at")),
                r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.PostRevision => await db.SingleAsync(
            "SELECT id, post_id, revision_no, author_id, body, created_at, content_hash, ledger_seq FROM social.post_revisions WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.PostRevision(r.Get<long>("id"), r.Get<long>("post_id"), r.Get<int>("revision_no"), r.Get<int>("author_id"),
                r.Get<string>("body"), r.Get<DateTimeOffset>("created_at")),
                r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.Call => await db.SingleAsync(
            "SELECT id, post_id, author_id, fixture_id, template, params::text AS params, confidence, locks_at, created_at, content_hash, ledger_seq FROM social.calls WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.Call(r.Get<long>("id"), r.Get<long>("post_id"), r.Get<int>("author_id"), r.Get<int>("fixture_id"),
                r.Get<string>("template"), CallReader.ParseParams(r.Get<string>("params")), r.Get<short>("confidence"), r.Get<DateTimeOffset>("locks_at"),
                r.Get<DateTimeOffset>("created_at")), r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.CallVote => await db.SingleAsync(
            "SELECT id, call_id, user_id, side, created_at, content_hash, ledger_seq FROM social.call_votes WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.CallVote(r.Get<long>("id"), r.Get<long>("call_id"), r.Get<int>("user_id"), r.Get<string>("side"),
                r.Get<DateTimeOffset>("created_at")), r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.RoomMessage => await db.SingleAsync(
            "SELECT id, room_id, author_id, body, created_at, content_hash, ledger_seq FROM social.room_messages WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.RoomMessage(r.Get<long>("id"), r.Get<long>("room_id"), r.Get<int>("author_id"), r.Get<string>("body"),
                r.Get<DateTimeOffset>("created_at")), r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.ModAction => await db.SingleAsync(
            "SELECT id, moderator_id, action, target_type, target_id, reason, created_at, content_hash, ledger_seq FROM social.mod_actions WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.ModAction(r.Get<long>("id"), r.Opt<int>("moderator_id"), r.Get<string>("action"), r.Get<string>("target_type"),
                r.Get<long>("target_id"), r.Get<string>("reason"), r.Get<DateTimeOffset>("created_at")),
                r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.CallResolution => await db.SingleAsync("""
            SELECT id, call_id, status, outcome_detail, agree_count, disagree_count, late_votes, invalid_votes, points, created_at, content_hash, ledger_seq
            FROM social.call_resolutions WHERE id = @id
            """, new { id }, r => new LoadedRecord(Records.CallResolution(r.Get<long>("id"), r.Get<long>("call_id"), r.Get<string>("status"),
                r.Get<string>("outcome_detail"), r.Get<int>("agree_count"), r.Get<int>("disagree_count"), r.Get<int>("late_votes"), r.Get<int>("invalid_votes"),
                r.Get<decimal>("points"), r.Get<DateTimeOffset>("created_at")), r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.AuthorRemove => await db.SingleAsync(
            "SELECT id, target_type, target_id, author_id, created_at, content_hash, ledger_seq FROM social.author_removals WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.AuthorRemove(r.Get<long>("id"), r.Get<string>("target_type"), r.Get<long>("target_id"), r.Get<int>("author_id"),
                r.Get<DateTimeOffset>("created_at")), r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.MatchPick => await db.SingleAsync(
            "SELECT id, fixture_id, user_id, pick, created_at, content_hash, ledger_seq FROM social.match_picks WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.MatchPick(r.Get<long>("id"), r.Get<int>("fixture_id"), r.Get<int>("user_id"), r.Get<string>("pick"),
                r.Get<DateTimeOffset>("created_at")), r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.PickSnapshot => await db.SingleAsync("""
            SELECT id, fixture_id, home, draw, away, total, counted_total, sources::text AS sources, taken_at, content_hash, ledger_seq
            FROM social.pick_snapshots WHERE id = @id
            """, new { id }, r => new LoadedRecord(Records.PickSnapshot(r.Get<long>("id"), r.Get<int>("fixture_id"), r.Get<int>("home"), r.Get<int>("draw"),
                r.Get<int>("away"), r.Get<int>("total"), r.Get<int>("counted_total"), CallReader.ParseParams(r.Get<string>("sources")), r.Get<DateTimeOffset>("taken_at")),
                r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("taken_at")), ct),
        RecordTypes.PickSwitch => await db.SingleAsync(
            "SELECT id, fixture_id, user_id, from_pick, to_pick, reason, post_id, created_at, content_hash, ledger_seq FROM social.pick_switches WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.PickSwitch(r.Get<long>("id"), r.Get<int>("fixture_id"), r.Get<int>("user_id"), r.Get<string>("from_pick"),
                r.Get<string>("to_pick"), r.Get<string>("reason"), r.Get<long>("post_id"), r.Get<DateTimeOffset>("created_at")),
                r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.HalftimeSnapshot => await db.SingleAsync(
            "SELECT id, fixture_id, home_score, away_score, counted_total, switched, detail, taken_at, content_hash, ledger_seq FROM social.halftime_snapshots WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.HalftimeSnapshot(r.Get<long>("id"), r.Get<int>("fixture_id"), r.Opt<short>("home_score"), r.Opt<short>("away_score"),
                r.Get<int>("counted_total"), r.Get<int>("switched"), r.Get<string>("detail"), r.Get<DateTimeOffset>("taken_at")),
                r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("taken_at")), ct),
        RecordTypes.MotmVote => await db.SingleAsync(
            "SELECT id, fixture_id, user_id, player_id, created_at, content_hash, ledger_seq FROM social.motm_votes WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.MotmVote(r.Get<long>("id"), r.Get<int>("fixture_id"), r.Get<int>("user_id"), r.Get<long>("player_id"),
                r.Get<DateTimeOffset>("created_at")), r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.MotmResult => await db.SingleAsync(
            "SELECT id, fixture_id, total_votes, counted_total, detail, closed_at, content_hash, ledger_seq FROM social.motm_results WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.MotmResult(r.Get<long>("id"), r.Get<int>("fixture_id"), r.Get<int>("total_votes"), r.Get<int>("counted_total"),
                r.Get<string>("detail"), r.Get<DateTimeOffset>("closed_at")), r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("closed_at")), ct),
        RecordTypes.MotwVote => await db.SingleAsync(
            "SELECT id, gameweek_id, user_id, player_id, created_at, content_hash, ledger_seq FROM social.motw_votes WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.MotwVote(r.Get<long>("id"), r.Get<int>("gameweek_id"), r.Get<int>("user_id"), r.Get<long>("player_id"),
                r.Get<DateTimeOffset>("created_at")), r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("created_at")), ct),
        RecordTypes.MotwResult => await db.SingleAsync(
            "SELECT id, gameweek_id, total_votes, counted_total, detail, closed_at, content_hash, ledger_seq FROM social.motw_results WHERE id = @id",
            new { id }, r => new LoadedRecord(Records.MotwResult(r.Get<long>("id"), r.Get<int>("gameweek_id"), r.Get<int>("total_votes"), r.Get<int>("counted_total"),
                r.Get<string>("detail"), r.Get<DateTimeOffset>("closed_at")), r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Get<DateTimeOffset>("closed_at")), ct),
        _ => throw ApiProblem.BadRequest("invalid_record_type", $"type must be one of: {string.Join(", ", RecordTypes.All.Order())}."),
    };
}
