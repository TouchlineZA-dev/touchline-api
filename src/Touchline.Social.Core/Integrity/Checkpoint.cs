namespace Touchline.Social.Core.Integrity;

/// <summary>The newest entry of one chain at checkpoint time.</summary>
public sealed record ChainHead(string Chain, long Seq, byte[] EntryHash);

/// <summary>
/// A fingerprint of every chain at one moment. Once the root hash is published somewhere the team doesn't
/// control alone (a public GitHub repo), no one, including us, can rewrite history before that moment
/// without the root no longer matching.
/// </summary>
public static class Checkpoint
{
    public static byte[] RootHash(IEnumerable<ChainHead> heads, long lastSeq, DateTimeOffset createdAt)
    {
        var record = new CanonicalRecord("checkpoint")
            .Add("created_at", createdAt)
            .Add("last_seq", lastSeq);
        var lines = heads
            .OrderBy(h => h.Chain, StringComparer.Ordinal)
            .Select(h => $"{h.Chain} {h.Seq} {Hashing.ToHex(h.EntryHash)}");
        record.Add("heads", string.Join("\n", lines));
        return record.Hash();
    }
}
