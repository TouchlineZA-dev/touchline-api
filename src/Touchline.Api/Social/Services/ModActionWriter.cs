using Touchline.Api.Social.Data;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>
/// Writes one signed social.mod_actions row in the caller's transaction ("mod" chain): id from the sequence, the canonical
/// record hashed and signed into the ledger, then the row. Used by moderators' actions (ModerationService) and by the
/// language policy's automatic mutes (TextPolicy).
/// </summary>
public static class ModActionWriter
{
    public static async Task<(long Id, DateTimeOffset At)> WriteAsync(DbSession tx, LedgerWriter ledger, TimeProvider time, int? moderatorId, string action,
        string targetType, long targetId, string reason, CancellationToken ct)
    {
        var id = await tx.ScalarAsync<long>("SELECT nextval('social.mod_actions_id_seq')", null, ct);
        var at = Timestamps.Now(time);
        var entry = await ledger.AppendAsync(tx, Chains.Moderation, RecordTypes.ModAction, id,
            Records.ModAction(id, moderatorId, action, targetType, targetId, reason, at), at, ct);
        await tx.ExecuteAsync("""
            INSERT INTO social.mod_actions (id, moderator_id, action, target_type, target_id, reason, created_at, content_hash, signature, key_id, ledger_seq)
            VALUES (@id, @moderatorId, @action, @targetType, @targetId, @reason, @at, @hash, @signature, @keyId, @seq)
            """, new { id, moderatorId, action, targetType, targetId, reason, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
        return (id, at);
    }
}
