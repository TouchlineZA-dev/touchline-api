using Touchline.Api.Social.Data;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>
/// Writes one signed social.author_removals row in the caller's transaction, in the removed record's own chain (the
/// thread's or the room's). The removed row is never changed or deleted.
/// </summary>
public static class AuthorRemovals
{
    public static async Task<long> WriteAsync(DbSession tx, LedgerWriter ledger, TimeProvider time, string chain, string targetType, long targetId,
        int authorId, CancellationToken ct)
    {
        var id = await tx.ScalarAsync<long>("SELECT nextval('social.author_removals_id_seq')", null, ct);
        var at = Timestamps.Now(time);
        var entry = await ledger.AppendAsync(tx, chain, RecordTypes.AuthorRemove, id, Records.AuthorRemove(id, targetType, targetId, authorId, at), at, ct);
        await tx.ExecuteAsync("""
            INSERT INTO social.author_removals (id, target_type, target_id, author_id, created_at, content_hash, signature, key_id, ledger_seq)
            VALUES (@id, @targetType, @targetId, @authorId, @at, @hash, @signature, @keyId, @seq)
            """, new { id, targetType, targetId, authorId, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
        return id;
    }
}
