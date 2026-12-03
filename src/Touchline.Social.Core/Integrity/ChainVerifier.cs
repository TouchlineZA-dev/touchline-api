namespace Touchline.Social.Core.Integrity;

/// <summary>A ledger row as read back from the database.</summary>
public sealed record StoredLedgerEntry(
    long Seq,
    string Chain,
    string RecordType,
    long RecordId,
    byte[] ContentHash,
    byte[] PrevHash,
    byte[] EntryHash,
    byte[] Signature,
    string KeyId,
    DateTimeOffset CreatedAt)
{
    public LedgerEntry ToEntry() => new(Chain, RecordType, RecordId, ContentHash, PrevHash, CreatedAt);
}

/// <summary>What was checked, and the first problem found (null when everything checks out).</summary>
public sealed record ChainCheck(string Chain, int EntriesChecked, long? LastSeq, string? HeadHash, long? FailedAtSeq, string? Problem)
{
    public bool Ok => Problem is null;
}

/// <summary>
/// Walks a chain from its first entry (or from a known-good entry) and checks that every entry's hash is
/// what its fields say, that it links to the entry before it, and that its signature is valid.
/// </summary>
public static class ChainVerifier
{
    /// <param name="entries">The chain's entries in seq order.</param>
    /// <param name="expectedPrev">The hash the first entry must link to: the zero hash when starting from the
    /// beginning, or the entry hash of the last entry already checked.</param>
    public static ChainCheck Verify(string chain, IReadOnlyList<StoredLedgerEntry> entries, SigningKeyRing keys, byte[]? expectedPrev = null)
    {
        var prev = expectedPrev ?? Hashing.ZeroHash;
        long? lastSeq = null;
        var count = 0;
        foreach (var e in entries)
        {
            if (e.Chain != chain)
                return Fail(e, $"entry {e.Seq} belongs to chain '{e.Chain}', not '{chain}'");
            if (lastSeq is not null && e.Seq <= lastSeq)
                return Fail(e, $"entries are out of order at seq {e.Seq}");
            if (!Hashing.Same(e.PrevHash, prev))
                return Fail(e, $"entry {e.Seq} doesn't link to the entry before it (a record was removed, inserted or changed)");
            var computed = e.ToEntry().ComputeEntryHash();
            if (!Hashing.Same(computed, e.EntryHash))
                return Fail(e, $"entry {e.Seq}'s hash doesn't match its fields (the entry was changed)");
            if (!keys.Knows(e.KeyId))
                return Fail(e, $"entry {e.Seq} was signed with an unknown key '{e.KeyId}'");
            if (!keys.Verify(e.KeyId, e.EntryHash, e.Signature))
                return Fail(e, $"entry {e.Seq}'s signature is not valid");
            prev = e.EntryHash;
            lastSeq = e.Seq;
            count++;
        }
        return new ChainCheck(chain, count, lastSeq, lastSeq is null ? null : Hashing.ToHex(prev), null, null);

        ChainCheck Fail(StoredLedgerEntry e, string problem) =>
            new(chain, count, lastSeq, lastSeq is null ? null : Hashing.ToHex(prev), e.Seq, problem);
    }

    /// <summary>
    /// Checks one record against its ledger entry: the record's content hash (recomputed from the row) must
    /// equal both the stored hash and the hash in the ledger, and the ledger entry must be intact and signed.
    /// </summary>
    public static RecordCheck VerifyRecord(CanonicalRecord recomputed, byte[] storedContentHash, StoredLedgerEntry entry, SigningKeyRing keys)
    {
        var contentHash = recomputed.Hash();
        // The entry must be this kind of record: a post's row checked against a Call's ledger entry is a mismatch
        // even if a caller looked the entry up wrongly.
        var contentMatches = entry.RecordType == recomputed.RecordType
            && Hashing.Same(contentHash, storedContentHash) && Hashing.Same(contentHash, entry.ContentHash);
        var entryIntact = Hashing.Same(entry.ToEntry().ComputeEntryHash(), entry.EntryHash);
        var signatureValid = keys.Verify(entry.KeyId, entry.EntryHash, entry.Signature);
        string? problem =
            !contentMatches ? "The record's content doesn't match the hash it was published with: it was changed after publishing."
            : !entryIntact ? "The ledger entry doesn't match its own fields: it was changed."
            : !signatureValid ? "The signature isn't valid for this record."
            : null;
        return new RecordCheck(Hashing.ToHex(contentHash), contentMatches, entryIntact, signatureValid, problem);
    }
}

public sealed record RecordCheck(string ContentHash, bool ContentMatches, bool EntryIntact, bool SignatureValid, string? Problem)
{
    public bool Ok => Problem is null;
}
