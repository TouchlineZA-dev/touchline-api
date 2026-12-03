using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Touchline.Api.Social.Data;
using Touchline.Social.Core;
using Touchline.Social.Core.Calls;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>The "Resolution" section.</summary>
public sealed class ResolutionOptions
{
    public const string SectionName = "Social:Resolution";

    public bool Enabled { get; set; } = true;

    public int PollMinutes { get; set; } = 5;

    /// <summary>Calls read per page; a pass pages through every open Call past its lock.</summary>
    public int BatchSize { get; set; } = 500;
}

/// <summary>Records that failed verification in this process, for GET /api/v1/social/health ("integrity").</summary>
public sealed class IntegrityCounters
{
    private readonly ConcurrentDictionary<string, byte> _failed = new();

    /// <summary>Distinct records that failed (a Call that fails every pass counts once).</summary>
    public int Failures => _failed.Count;

    public void Failed(string recordType, long id) => _failed.TryAdd($"{recordType}:{id}", 0);
}

public sealed record ResolutionPass(int Checked, int Resolved, int Pending, int IntegrityFailures, int Errors);

/// <summary>
/// Resolves Calls whose lock has passed (Core CallResolver) and scores them (Core CallScore). Review fixes:
/// - M4: a pass pages through ALL open Calls past their lock (keyset on locks_at, id), so pending Calls can't hold up
///   newer ones; errors are caught per Call; a Call that fails verification is flagged (verification_failed_at) and
///   skipped from then on.
/// - M3: every Call is verified first (record recomputed from the row, against content_hash, its ledger entry and the
///   signature), and so is every vote before it's counted. The outcome is written as a signed call_resolution record in
///   the thread's chain, in the same transaction as the Call's status update; the database refuses a resolution whose
///   points don't match the formula and a status change without its resolution row.
/// - M2: votes cast at or after the effective kickoff (the earlier of locks_at and the fixture's current kickoff) aren't
///   counted; how many were left out is recorded in the resolution.
/// The status update only applies to a Call still open, after locking it, so two instances never score a Call twice.
/// Needs migration 003; before it, a pass refuses to run (nothing would be signed).
/// </summary>
public sealed class CallResolutionService(Db db, LedgerWriter ledger, LedgerReader ledgerReader, RecordLoader records, IntegrityKeys keys,
    IntegrityCounters counters, SchemaInfo schema, IOptions<SocialRules> rules, IOptions<ResolutionOptions> options, TimeProvider time,
    ILogger<CallResolutionService> logger)
{
    private sealed record OpenCall(long Id, long PostId, long ThreadId, int AuthorId, int FixtureId, string Template, string ParamsJson,
        int Confidence, DateTimeOffset LocksAt, DateTimeOffset CreatedAt, byte[] ContentHash, long LedgerSeq, short? StateId, short? Home, short? Away,
        DateTimeOffset? Kickoff);

    public async Task<ResolutionPass> RunPassAsync(CancellationToken ct)
    {
        if (!await schema.HardeningAsync(ct))
        {
            throw ApiProblem.Unavailable("schema_not_ready", "Resolving Calls needs migration 003 (signed resolutions). Nothing was resolved.");
        }

        int seen = 0, resolved = 0, pending = 0, failures = 0, errors = 0;
        var afterLock = DateTimeOffset.UnixEpoch;
        var afterId = 0L;
        while (!ct.IsCancellationRequested)
        {
            var page = await db.QueryAsync("""
                SELECT c.id, c.post_id, p.thread_id, c.author_id, c.fixture_id, c.template, c.params::text AS params, c.confidence, c.locks_at,
                       c.created_at, c.content_hash, c.ledger_seq, f.state_id, f.home_score, f.away_score, f.starting_at
                FROM social.calls c
                JOIN social.posts p ON p.id = c.post_id
                LEFT JOIN football.fixtures f ON f.id = c.fixture_id
                WHERE c.status = 'open' AND c.verification_failed_at IS NULL
                  AND LEAST(c.locks_at, COALESCE(f.starting_at, c.locks_at)) <= now()
                  AND (c.locks_at, c.id) > (@afterLock, @afterId)
                ORDER BY c.locks_at, c.id
                LIMIT @batch
                """, new { afterLock, afterId, batch = Math.Max(1, options.Value.BatchSize) }, r => new OpenCall(
                    r.Get<long>("id"), r.Get<long>("post_id"), r.Get<long>("thread_id"), r.Get<int>("author_id"), r.Get<int>("fixture_id"),
                    r.Get<string>("template"), r.Get<string>("params"), r.Get<short>("confidence"), r.Get<DateTimeOffset>("locks_at"),
                    r.Get<DateTimeOffset>("created_at"), r.Get<byte[]>("content_hash"), r.Get<long>("ledger_seq"), r.Opt<short>("state_id"),
                    r.Opt<short>("home_score"), r.Opt<short>("away_score"), r.Opt<DateTimeOffset>("starting_at")), ct);
            if (page.Count == 0) break;
            (afterLock, afterId) = (page[^1].LocksAt, page[^1].Id);

            foreach (var call in page)
            {
                seen++;
                try
                {
                    switch (await ResolveOneAsync(call, ct))
                    {
                        case Outcome.Resolved: resolved++; break;
                        case Outcome.Pending: pending++; break;
                        case Outcome.Failed: failures++; break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One bad row never stops the pass (review M4).
                    errors++;
                    logger.LogError(ex, "Call resolution: Call {CallId} failed; it will be retried next pass", call.Id);
                }
            }
        }
        return new ResolutionPass(seen, resolved, pending, failures, errors);
    }

    private enum Outcome { Resolved, Pending, Failed, Skipped }

    private async Task<Outcome> ResolveOneAsync(OpenCall call, CancellationToken ct)
    {
        var parameters = CallReader.ParseParams(call.ParamsJson);
        var kickoff = call.Kickoff ?? call.LocksAt;
        var resolution = CallResolver.Resolve(call.Template, parameters, new FixtureResult(call.StateId, call.Home, call.Away, kickoff), time.GetUtcNow(), rules.Value);
        if (resolution.Outcome == CallOutcome.Pending) return Outcome.Pending;

        var problem = await VerifyCallAsync(call, parameters, ct);
        if (problem is not null)
        {
            counters.Failed(RecordTypes.Call, call.Id);
            await db.ExecuteAsync("UPDATE social.calls SET verification_failed_at = now() WHERE id = @id AND status = 'open'", new { id = call.Id }, ct);
            logger.LogCritical("Integrity failure: Call {CallId} was not scored and is skipped from now on because {Problem}", call.Id, problem);
            return Outcome.Failed;
        }

        // Count only votes cast before the effective kickoff whose own record verifies.
        var effectiveLock = CallService.EffectiveLock(call.LocksAt, call.Kickoff);
        var votes = await db.QueryAsync("SELECT id, side, created_at FROM social.call_votes WHERE call_id = @id ORDER BY id", new { id = call.Id },
            r => (Id: r.Get<long>("id"), Side: r.Get<string>("side"), At: r.Get<DateTimeOffset>("created_at")), ct);
        int agree = 0, disagree = 0, late = 0, invalid = 0;
        foreach (var vote in votes)
        {
            if (vote.At >= effectiveLock) { late++; continue; }
            if (await VerifyRecordAsync(RecordTypes.CallVote, vote.Id, ct) is { } voteProblem)
            {
                invalid++;
                counters.Failed(RecordTypes.CallVote, vote.Id);
                logger.LogCritical("Integrity failure: vote {VoteId} on Call {CallId} wasn't counted because {Problem}", vote.Id, call.Id, voteProblem);
                continue;
            }
            if (vote.Side == "agree") agree++; else disagree++;
        }

        var points = CallScore.Points(resolution.Outcome, call.Confidence, CallScore.DisagreeShare(agree, disagree), rules.Value);
        var status = resolution.Outcome switch
        {
            CallOutcome.Won => "won",
            CallOutcome.Lost => "lost",
            _ => "void",
        };
        var written = await ledger.InSignedTransactionAsync(async tx =>
        {
            await LedgerWriter.LockChainAsync(tx, Chains.Thread(call.ThreadId), ct);
            var stillOpen = await tx.ScalarAsync<string>("SELECT status FROM social.calls WHERE id = @id FOR UPDATE", new { id = call.Id }, ct) == "open";
            if (!stillOpen) return false;   // another instance resolved it first
            var id = await tx.ScalarAsync<long>("SELECT nextval('social.call_resolutions_id_seq')", null, ct);
            var at = Timestamps.Now(time);
            var entry = await ledger.AppendAsync(tx, Chains.Thread(call.ThreadId), RecordTypes.CallResolution, id,
                Records.CallResolution(id, call.Id, status, resolution.Detail, agree, disagree, late, invalid, points, at), at, ct);
            await tx.ExecuteAsync("""
                INSERT INTO social.call_resolutions (id, call_id, status, outcome_detail, agree_count, disagree_count, late_votes, invalid_votes, points,
                                                     created_at, content_hash, signature, key_id, ledger_seq)
                VALUES (@id, @callId, @status, @detail, @agree, @disagree, @late, @invalid, @points, @at, @hash, @signature, @keyId, @seq)
                """, new
                {
                    id, callId = call.Id, status, detail = resolution.Detail, agree, disagree, late, invalid, points, at,
                    hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq,
                }, ct);
            var updated = await tx.ExecuteAsync("""
                UPDATE social.calls
                SET status = @status, outcome_detail = @detail, resolved_at = @at, points = @points, agree_count = @agree, disagree_count = @disagree,
                    resolution_id = @id
                WHERE id = @callId AND status = 'open'
                """, new { id, callId = call.Id, status, detail = resolution.Detail, at, points, agree, disagree }, ct);
            return updated == 1;
        }, ct);
        return written ? Outcome.Resolved : Outcome.Skipped;
    }

    private async Task<string?> VerifyCallAsync(OpenCall call, IReadOnlyDictionary<string, string> parameters, CancellationToken ct)
    {
        var record = Records.Call(call.Id, call.PostId, call.AuthorId, call.FixtureId, call.Template, parameters, call.Confidence, call.LocksAt, call.CreatedAt);
        var entry = await ledgerReader.RecordAsync(RecordTypes.Call, call.Id, ct);
        if (entry is null) return "it has no ledger entry";
        if (entry.Seq != call.LedgerSeq) return "its ledger_seq doesn't point at its ledger entry";
        return ChainVerifier.VerifyRecord(record, call.ContentHash, entry, keys.Signing).Problem;
    }

    /// <summary>Recomputes any record from its row and checks hash, ledger entry and signature. Null when it verifies.</summary>
    private async Task<string?> VerifyRecordAsync(string recordType, long id, CancellationToken ct)
    {
        var loaded = await records.LoadAsync(recordType, id, ct);
        if (loaded is null) return "its row is missing";
        var entry = await ledgerReader.RecordAsync(recordType, id, ct);
        if (entry is null) return "it has no ledger entry";
        if (entry.Seq != loaded.LedgerSeq) return "its ledger_seq doesn't point at its ledger entry";
        return ChainVerifier.VerifyRecord(loaded.Record, loaded.StoredContentHash, entry, keys.Signing).Problem;
    }
}
