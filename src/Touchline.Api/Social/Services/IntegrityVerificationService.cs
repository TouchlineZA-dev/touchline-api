using Microsoft.Extensions.Options;
using Touchline.Api.Social.Data;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>The "IntegrityVerifier" section.</summary>
public sealed class IntegrityVerifierOptions
{
    public const string SectionName = "Social:IntegrityVerifier";

    public bool Enabled { get; set; } = true;

    public int PollSeconds { get; set; } = 60;

    /// <summary>Ledger entries read per query.</summary>
    public int BatchSize { get; set; } = 1000;
}

public sealed record VerifierPass(int Chains, int Entries, int Failures);

/// <summary>
/// The background verifier (review M5). The database can't check ECDSA signatures, so someone holding the API's
/// database password could insert a record with a forged signature, or the owner could rewrite a row with the triggers
/// switched off. This walks every chain incrementally, from where it last stopped (social.chain_verification), and for
/// every entry checks the link to the entry before it, the entry hash, the signature, and the record itself (recomputed
/// from its row, against the stored and ledger hashes). On a failure it records it in social.integrity_failures, hides
/// what readers would see (a signed integrity_hide action with no moderator), logs at Critical and reports it in
/// /health. Responses carry "verified" from these results. This detects; it doesn't prevent (docs/integrity.md).
/// </summary>
public sealed class IntegrityVerificationService(Db db, LedgerReader ledger, RecordLoader records, IntegrityKeys keys, ModerationService moderation,
    SchemaInfo schema, IntegrityStatus status, IOptions<IntegrityVerifierOptions> options, ILogger<IntegrityVerificationService> logger)
{
    public async Task<VerifierPass> RunPassAsync(CancellationToken ct)
    {
        if (!await schema.HardeningAsync(ct)) return new VerifierPass(0, 0, 0);
        var chains = await db.QueryAsync("""
            SELECT l.chain FROM social.ledger l
            GROUP BY l.chain
            HAVING max(l.seq) > COALESCE((SELECT cv.verified_seq FROM social.chain_verification cv WHERE cv.chain = l.chain), 0)
            ORDER BY l.chain
            """, null, r => r.Get<string>("chain"), ct);

        int entries = 0, failures = 0;
        foreach (var chain in chains)
        {
            var (checkedEntries, failed) = await VerifyChainAsync(chain, ct);
            entries += checkedEntries;
            failures += failed;
        }
        status.Passed();
        return new VerifierPass(chains.Count, entries, failures);
    }

    private async Task<(int Entries, int Failures)> VerifyChainAsync(string chain, CancellationToken ct)
    {
        var state = await db.SingleAsync("SELECT verified_seq, verified_hash FROM social.chain_verification WHERE chain = @chain", new { chain },
            r => (Seq: r.Get<long>("verified_seq"), Hash: r.Get<byte[]>("verified_hash")), ct);
        var prev = state == default ? Hashing.ZeroHash : state.Hash;
        var from = state == default ? 0 : state.Seq + 1;
        int count = 0, failures = 0;
        var batch = Math.Max(1, options.Value.BatchSize);
        while (true)
        {
            var page = await ledger.ChainAsync(chain, from, batch, ct);
            if (page.Count == 0) break;
            foreach (var e in page)
            {
                var problem = await CheckEntryAsync(e, prev, ct);
                if (problem is not null)
                {
                    failures++;
                    await RecordFailureAsync(e, problem, ct);
                }
                // Carry on from the entry as stored, so one bad entry doesn't fail everything after it.
                prev = e.EntryHash;
                count++;
            }
            var last = page[^1];
            await db.ExecuteAsync("""
                INSERT INTO social.chain_verification (chain, verified_seq, verified_hash, checked_at) VALUES (@chain, @seq, @hash, now())
                ON CONFLICT (chain) DO UPDATE SET verified_seq = EXCLUDED.verified_seq, verified_hash = EXCLUDED.verified_hash, checked_at = EXCLUDED.checked_at
                """, new { chain, seq = last.Seq, hash = last.EntryHash }, ct);
            if (page.Count < batch) break;
            from = last.Seq + 1;
        }
        return (count, failures);
    }

    /// <summary>Null when the entry and its record check out, otherwise what's wrong.</summary>
    public async Task<string?> CheckEntryAsync(StoredLedgerEntry e, byte[] prev, CancellationToken ct)
    {
        if (!Hashing.Same(e.PrevHash, prev)) return "it doesn't link to the entry before it (an entry was removed, inserted or changed)";
        if (!Hashing.Same(e.ToEntry().ComputeEntryHash(), e.EntryHash)) return "its ledger entry doesn't match its own fields";
        if (!keys.Signing.Knows(e.KeyId)) return $"it was signed with an unknown key '{e.KeyId}'";
        if (!keys.Signing.Verify(e.KeyId, e.EntryHash, e.Signature)) return "its signature isn't valid";
        var loaded = await records.LoadAsync(e.RecordType, e.RecordId, ct);
        if (loaded is null) return "its row is missing";
        if (loaded.LedgerSeq != e.Seq) return "its row doesn't point at this ledger entry";
        return ChainVerifier.VerifyRecord(loaded.Record, loaded.StoredContentHash, e, keys.Signing).Problem;
    }

    private async Task RecordFailureAsync(StoredLedgerEntry e, string problem, CancellationToken ct)
    {
        if (await db.ScalarAsync<long?>("SELECT id FROM social.integrity_failures WHERE record_type = @t AND record_id = @id",
                new { t = e.RecordType, id = e.RecordId }, ct) is not null)
        {
            return;
        }
        long? actionId = null;
        if (await HideTargetAsync(e.RecordType, e.RecordId, ct) is { } target)
        {
            try
            {
                actionId = await moderation.SystemHideAsync(target.Type, target.Id, problem, ct);
            }
            catch (ApiProblem p) when (p.Code == "target_not_found")
            {
                // Nothing to hide (the row itself is missing); the failure record below is still written.
            }
        }
        await db.ExecuteAsync("""
            INSERT INTO social.integrity_failures (seq, chain, record_type, record_id, problem, action_id)
            VALUES (@seq, @chain, @type, @id, @problem, @actionId)
            ON CONFLICT (record_type, record_id) DO NOTHING
            """, new { seq = e.Seq, chain = e.Chain, type = e.RecordType, id = e.RecordId, problem, actionId }, ct);
        logger.LogCritical("Integrity failure: {RecordType} {RecordId} (ledger seq {Seq}, chain {Chain}) {Problem}; hidden by action {ActionId}",
            e.RecordType, e.RecordId, e.Seq, e.Chain, problem, actionId);
    }

    /// <summary>
    /// What readers see of a failed record, to hide: a thread, post or room message itself; a revision's or a Call's post.
    /// A failed vote, resolution or mod action has nothing to hide: votes that fail aren't counted, a resolution that
    /// fails isn't shown or scored, and the failure record covers a mod action.
    /// </summary>
    private async Task<(string Type, long Id)?> HideTargetAsync(string recordType, long id, CancellationToken ct) => recordType switch
    {
        RecordTypes.Thread => ("thread", id),
        RecordTypes.Post => ("post", id),
        RecordTypes.RoomMessage => ("room_message", id),
        RecordTypes.PostRevision => await db.ScalarAsync<long?>("SELECT post_id FROM social.post_revisions WHERE id = @id", new { id }, ct) is { } p ? ("post", p) : null,
        RecordTypes.Call => await db.ScalarAsync<long?>("SELECT post_id FROM social.calls WHERE id = @id", new { id }, ct) is { } c ? ("post", c) : null,
        _ => null,
    };
}

/// <summary>Integrity in GET /api/v1/social/health: failures recorded (durable) and the verifier's progress.</summary>
public sealed class IntegrityStatus(Db db, SchemaInfo schema, IntegrityCounters counters, TimeProvider time, IOptions<IntegrityVerifierOptions> options,
    ILogger<IntegrityStatus> logger) : IHealthContributor
{
    private DateTimeOffset? _lastPass;
    private string? _lastError;

    public string Name => "integrity";

    public void Passed()
    {
        _lastPass = time.GetUtcNow();
        _lastError = null;
    }

    public void Failed(Exception ex) => _lastError = ex.GetType().Name;

    public async Task<object?> ReportAsync(CancellationToken ct)
    {
        int? recorded = null;
        try
        {
            if (await schema.HardeningAsync(ct))
            {
                recorded = await db.ScalarAsync<int>("""
                    SELECT (SELECT count(*) FROM social.integrity_failures)::int + (SELECT count(*) FROM social.calls WHERE verification_failed_at IS NOT NULL)::int
                    """, null, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Health: couldn't count integrity failures");
        }
        return new
        {
            // Durable count when migration 003 is live; this process's own count otherwise.
            integrityFailures = recorded ?? counters.Failures,
            verifier = new
            {
                enabled = options.Value.Enabled,
                lastPassAt = _lastPass,
                lagSeconds = _lastPass is { } at ? (int?)Math.Round((time.GetUtcNow() - at).TotalSeconds) : null,
                lastError = _lastError,
            },
        };
    }
}
