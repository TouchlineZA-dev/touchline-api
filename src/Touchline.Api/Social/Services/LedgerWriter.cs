using Npgsql;
using Touchline.Api.Social.Data;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>What a content row stores about its signed ledger entry.</summary>
public sealed record LedgerAppend(long Seq, byte[] ContentHash, byte[] PrevHash, byte[] EntryHash, byte[] Signature, string KeyId)
{
    public string ContentHashHex => Hashing.ToHex(ContentHash);
}

/// <summary>
/// Appends signed entries to the hash chains in social.ledger (docs/integrity.md). Always used inside the caller's
/// transaction, so a content row never exists without its ledger entry and signature:
/// <code>
/// await ledger.InSignedTransactionAsync(async tx =>
/// {
///     var id = await tx.ScalarAsync&lt;long&gt;("SELECT nextval('social.posts_id_seq')");   // id first: it's inside the hash
///     var record = Records.Post(id, ...);
///     var entry = await ledger.AppendAsync(tx, Chains.Thread(threadId), RecordTypes.Post, id, record, createdAt);
///     await tx.ExecuteAsync("INSERT INTO social.posts (..., content_hash, signature, key_id, ledger_seq) ...", ...);
/// });
/// </code>
/// </summary>
public sealed class LedgerWriter(Db db, IntegrityKeys keys, ILogger<LedgerWriter> logger)
{
    /// <summary>
    /// Runs <paramref name="work"/> in a transaction. If two writers raced on a chain head (a unique violation on
    /// (chain, prev_hash), or the trigger's "doesn't extend the head"), the whole transaction is retried once: the
    /// work runs again from the start, with fresh ids and a fresh head.
    /// </summary>
    public async Task<T> InSignedTransactionAsync<T>(Func<DbSession, Task<T>> work, CancellationToken ct = default)
    {
        try
        {
            return await db.InTransactionAsync(work, ct);
        }
        catch (PostgresException ex) when (IsChainRace(ex))
        {
            logger.LogWarning("Ledger race on a chain head ({Constraint}); retrying the transaction once", ex.ConstraintName ?? "trigger");
            return await db.InTransactionAsync(work, ct);
        }
    }

    /// <summary>
    /// Locks the chain for the rest of the transaction, reads its head, and inserts the signed entry for
    /// <paramref name="record"/>. <paramref name="createdAt"/> must be the value stored on the content row and in
    /// the record (truncated to microseconds; see <see cref="Timestamps"/>).
    /// </summary>
    public async Task<LedgerAppend> AppendAsync(DbSession tx, string chain, string recordType, long recordId, CanonicalRecord record,
        DateTimeOffset createdAt, CancellationToken ct = default)
    {
        if (tx.Transaction is null) throw new InvalidOperationException("Ledger entries are written only inside a transaction.");
        if (record.RecordType != recordType) throw new ArgumentException($"A {record.RecordType} record can't be written as {recordType}.", nameof(record));
        if (Timestamps.Truncate(createdAt) != createdAt) throw new ArgumentException("createdAt must be truncated to microseconds.", nameof(createdAt));

        await LockChainAsync(tx, chain, ct);
        var head = await tx.ScalarAsync<byte[]>(
            "SELECT entry_hash FROM social.ledger WHERE chain = @chain ORDER BY seq DESC LIMIT 1", new { chain }, ct) ?? Hashing.ZeroHash;

        var contentHash = record.Hash();
        var entryHash = new LedgerEntry(chain, recordType, recordId, contentHash, head, createdAt).ComputeEntryHash();
        var signature = keys.Signing.Sign(entryHash);

        var seq = await tx.ScalarAsync<long>("""
            INSERT INTO social.ledger (chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at)
            VALUES (@chain, @recordType, @recordId, @contentHash, @head, @entryHash, @signature, @keyId, @createdAt)
            RETURNING seq
            """, new { chain, recordType, recordId, contentHash, head, entryHash, signature = signature.Bytes, keyId = signature.KeyId, createdAt }, ct);
        return new LedgerAppend(seq, contentHash, head, entryHash, signature.Bytes, signature.KeyId);
    }

    /// <summary>
    /// Serialises writers of this chain until the transaction ends; other chains aren't blocked. Taking it again
    /// in the same transaction is harmless. Take it before reading anything the record depends on (a revision
    /// number, whether a system thread exists) so the read and the write can't interleave with another writer.
    /// </summary>
    public static Task LockChainAsync(DbSession tx, string chain, CancellationToken ct = default) =>
        tx.Transaction is null
            ? throw new InvalidOperationException("Chain locks are taken only inside a transaction.")
            : tx.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtextextended(@chain, 0))", new { chain }, ct);

    /// <summary>Two writers extended the same head: the fork guard or the head trigger refused the second.</summary>
    public static bool IsChainRace(PostgresException ex) =>
        ex.SqlState == PostgresErrorCodes.UniqueViolation
        && (ex.ConstraintName == "uq_ledger_chain_prev" || ex.MessageText.Contains("prev_hash does not match", StringComparison.Ordinal));
}
