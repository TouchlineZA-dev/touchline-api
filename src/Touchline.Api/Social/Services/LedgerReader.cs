using System.Data.Common;
using Touchline.Api.Social.Data;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>Reads ledger entries back for verification.</summary>
public sealed class LedgerReader(Db db)
{
    private const string Columns = "seq, chain, record_type, record_id, content_hash, prev_hash, entry_hash, signature, key_id, created_at";

    /// <summary>A chain's entries in seq order, starting at <paramref name="fromSeq"/> (inclusive).</summary>
    public Task<List<StoredLedgerEntry>> ChainAsync(string chain, long fromSeq = 0, int limit = 5000, CancellationToken ct = default) =>
        db.QueryAsync($"SELECT {Columns} FROM social.ledger WHERE chain = @chain AND seq >= @fromSeq ORDER BY seq LIMIT @limit",
            new { chain, fromSeq, limit }, Map, ct);

    /// <summary>The entry hash just before <paramref name="seq"/> in the chain (the zero hash at the start).</summary>
    public async Task<byte[]> PrevOfAsync(string chain, long seq, CancellationToken ct = default) =>
        await db.ScalarAsync<byte[]>("SELECT entry_hash FROM social.ledger WHERE chain = @chain AND seq < @seq ORDER BY seq DESC LIMIT 1",
            new { chain, seq }, ct) ?? Hashing.ZeroHash;

    public Task<StoredLedgerEntry?> RecordAsync(string recordType, long recordId, CancellationToken ct = default) =>
        db.SingleAsync($"SELECT {Columns} FROM social.ledger WHERE record_type = @recordType AND record_id = @recordId",
            new { recordType, recordId }, Map, ct);

    public static StoredLedgerEntry Map(DbDataReader r) => new(
        r.Get<long>("seq"), r.Get<string>("chain"), r.Get<string>("record_type"), r.Get<long>("record_id"),
        r.Get<byte[]>("content_hash"), r.Get<byte[]>("prev_hash"), r.Get<byte[]>("entry_hash"), r.Get<byte[]>("signature"),
        r.Get<string>("key_id"), r.Get<DateTimeOffset>("created_at"));
}
