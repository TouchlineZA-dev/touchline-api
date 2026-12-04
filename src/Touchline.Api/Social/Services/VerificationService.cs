using System.Text.Json;
using System.Text.RegularExpressions;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Users;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

public sealed record VerificationChecks(bool ContentMatchesRow, bool ContentMatchesLedger, bool LedgerLinkMatches, bool EntryIntact, bool SignatureValid);

/// <summary>Everything needed to check a record independently (docs/integrity.md, "Verify a post yourself").</summary>
public sealed record RecordVerification(string RecordType, long RecordId, string Chain, string StoredContentHash, string RecomputedContentHash,
    string EntryHash, string PrevHash, long LedgerSeq, string KeyId, string Signature, DateTimeOffset CreatedAt, VerificationChecks Checks, bool Ok, string? Problem);

public sealed record ChainVerification(string Chain, long FromSeq, int Limit, int EntriesChecked, long? LastSeq, string? HeadHash, bool Ok,
    long? FailedAtSeq, string? Problem, long? NextFromSeq);

public sealed record CheckpointHead(string Chain, long Seq, string EntryHash);

/// <summary>A signed fingerprint of every chain head. RootMatches and SignatureValid are recomputed when read.</summary>
public sealed record CheckpointView(long Id, DateTimeOffset CreatedAt, int ChainCount, long LastSeq, IReadOnlyList<CheckpointHead> Heads, string RootHash,
    string Signature, string KeyId, bool RootMatches, bool SignatureValid);

/// <summary>Public verification of records, chains and checkpoints.</summary>
public sealed partial class VerificationService(Db db, RecordLoader records, LedgerReader ledger, IntegrityKeys keys, VerificationGate gate, TimeProvider time,
    SchemaInfo schema)
{
    public const int MaxChainLimit = 5000;

    [GeneratedRegex("^[a-z]+(:[0-9]+)?$")]
    private static partial Regex ChainName();

    /// <summary>Recomputes a record from its row and checks it against its stored hash, its ledger entry and the signature.</summary>
    public async Task<RecordVerification> RecordAsync(string recordType, long id, Viewer viewer, CancellationToken ct)
    {
        if (!RecordTypes.All.Contains(recordType))
            throw ApiProblem.BadRequest("invalid_record_type", $"type must be one of: {string.Join(", ", RecordTypes.All.Order())}.");
        if (recordType == RecordTypes.RoomMessage
            && await db.ScalarAsync<long?>("SELECT room_id FROM social.room_messages WHERE id = @id", new { id }, ct) is { } roomId)
        {
            await RequireRoomAccessAsync(roomId, viewer, ct);
        }
        // The record types migration 022 adds don't exist before it.
        if (recordType is RecordTypes.AuthorRemove or RecordTypes.MatchPick or RecordTypes.PickSnapshot && !await schema.FanZoneAsync(ct))
            throw ApiProblem.NotFound("record_not_found", $"There's no {recordType} with that id.");
        if (RecordTypes.HalftimeAwards.Contains(recordType) && !await schema.HalftimeAwardsAsync(ct))
            throw ApiProblem.NotFound("record_not_found", $"There's no {recordType} with that id.");
        // Removing a private room's message is part of that room's chain: the same members-only rule.
        if (recordType == RecordTypes.AuthorRemove
            && await db.ScalarAsync<long?>("""
                SELECT m.room_id FROM social.author_removals ar JOIN social.room_messages m ON m.id = ar.target_id
                WHERE ar.id = @id AND ar.target_type = 'room_message'
                """, new { id }, ct) is { } removedRoomId)
        {
            await RequireRoomAccessAsync(removedRoomId, viewer, ct);
        }
        var loaded = await records.LoadAsync(recordType, id, ct) ?? throw ApiProblem.NotFound("record_not_found", $"There's no {recordType} with that id.");
        var entry = await ledger.RecordAsync(recordType, id, ct)
            ?? throw ApiProblem.NotFound("record_not_found", $"The {recordType} has no ledger entry.");

        var recomputed = loaded.Record.Hash();
        var core = ChainVerifier.VerifyRecord(loaded.Record, loaded.StoredContentHash, entry, keys.Signing);
        var checks = new VerificationChecks(
            Hashing.Same(recomputed, loaded.StoredContentHash),
            Hashing.Same(recomputed, entry.ContentHash),
            entry.Seq == loaded.LedgerSeq,
            core.EntryIntact,
            core.SignatureValid);
        var problem = core.Problem ?? (checks.LedgerLinkMatches ? null : "The row's ledger_seq doesn't point at its ledger entry.");
        return new RecordVerification(recordType, id, entry.Chain, Hashing.ToHex(loaded.StoredContentHash), Hashing.ToHex(recomputed),
            Hashing.ToHex(entry.EntryHash), Hashing.ToHex(entry.PrevHash), entry.Seq, entry.KeyId, Convert.ToBase64String(entry.Signature),
            entry.CreatedAt, checks, problem is null, problem);
    }

    /// <summary>Walks up to <paramref name="limit"/> entries of a chain from <paramref name="fromSeq"/>, checking links, hashes and signatures.</summary>
    public async Task<ChainVerification> ChainAsync(string chain, long? fromSeq, int? limit, Viewer viewer, CancellationToken ct)
    {
        if (!ChainName().IsMatch(chain)) throw ApiProblem.BadRequest("invalid_chain", "A chain is named like threads, mod, thread:12 or room:7.");
        if (chain.StartsWith("room:", StringComparison.Ordinal)) await RequireRoomAccessAsync(long.Parse(chain[5..], System.Globalization.CultureInfo.InvariantCulture), viewer, ct);
        var max = Math.Clamp(limit ?? 1000, 1, MaxChainLimit);
        var from = Math.Max(0, fromSeq ?? 0);
        return await gate.RunAsync(async () =>
        {
        var entries = await ledger.ChainAsync(chain, from, max + 1, ct);
        if (entries.Count == 0) throw ApiProblem.NotFound("chain_not_found", "That chain has no entries from that point.");
        var page = entries.Take(max).ToList();
        var prev = await ledger.PrevOfAsync(chain, page[0].Seq, ct);
        var check = ChainVerifier.Verify(chain, page, keys.Signing, prev);
        return new ChainVerification(chain, from, max, check.EntriesChecked, check.LastSeq, check.HeadHash, check.Ok, check.FailedAtSeq, check.Problem,
            entries.Count > max ? entries[max].Seq : null);
        });
    }

    /// <summary>
    /// A private room's chain and messages are verifiable only by its members and moderators (review L4): counts, times
    /// and hashes would otherwise reveal its activity and let short messages be confirmed by guessing.
    /// </summary>
    private async Task RequireRoomAccessAsync(long roomId, Viewer viewer, CancellationToken ct)
    {
        if (viewer.IsModerator) return;
        var members = FanZoneSql.Members(await schema.FanZoneAsync(ct));
        var allowed = await db.ScalarAsync<bool?>($"""
            SELECT r.kind = 'public' OR EXISTS (SELECT 1 FROM {members} m WHERE m.room_id = r.id AND m.user_id = @me::integer)
            FROM social.rooms r WHERE r.id = @roomId
            """, new { roomId, me = viewer.Id }, ct);
        if (allowed == false) throw ApiProblem.Forbidden("not_a_member", "This is a private room. Only its members can verify its messages.");
    }

    /// <summary>Records every chain's head and a signed root hash over them in social.checkpoints.</summary>
    public async Task<CheckpointView> CreateCheckpointAsync(CancellationToken ct)
    {
        var heads = await db.QueryAsync("""
            SELECT DISTINCT ON (chain) chain, seq, entry_hash FROM social.ledger ORDER BY chain, seq DESC
            """, null, r => new ChainHead(r.Get<string>("chain"), r.Get<long>("seq"), r.Get<byte[]>("entry_hash")), ct);
        var lastSeq = heads.Count == 0 ? 0 : heads.Max(h => h.Seq);
        var at = Timestamps.Now(time);
        var root = Checkpoint.RootHash(heads, lastSeq, at);
        var signature = keys.Signing.Sign(root);
        var headsJson = JsonSerializer.Serialize(heads.OrderBy(h => h.Chain, StringComparer.Ordinal)
            .Select(h => new CheckpointHead(h.Chain, h.Seq, Hashing.ToHex(h.EntryHash))), JsonOptions);
        var id = await db.ScalarAsync<long>("""
            INSERT INTO social.checkpoints (created_at, chain_count, last_seq, heads, root_hash, signature, key_id)
            VALUES (@at, @count, @lastSeq, @headsJson::jsonb, @root, @signature, @keyId) RETURNING id
            """, new { at, count = heads.Count, lastSeq, headsJson, root, signature = signature.Bytes, keyId = signature.KeyId }, ct);
        return (await CheckpointAsync(id, ct))!;
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private const string CheckpointSelect = "SELECT id, created_at, chain_count, last_seq, heads::text AS heads, root_hash, signature, key_id FROM social.checkpoints";

    private CheckpointView MapCheckpoint(System.Data.Common.DbDataReader r)
    {
        var heads = JsonSerializer.Deserialize<List<CheckpointHead>>(r.Get<string>("heads"), JsonOptions) ?? [];
        var createdAt = r.Get<DateTimeOffset>("created_at");
        var lastSeq = r.Get<long>("last_seq");
        var root = r.Get<byte[]>("root_hash");
        var signature = r.Get<byte[]>("signature");
        var keyId = r.Get<string>("key_id");
        var recomputed = Checkpoint.RootHash(heads.Select(h => new ChainHead(h.Chain, h.Seq, Convert.FromHexString(h.EntryHash))), lastSeq, createdAt);
        return new CheckpointView(r.Get<long>("id"), createdAt, r.Get<int>("chain_count"), lastSeq, heads, Hashing.ToHex(root),
            Convert.ToBase64String(signature), keyId, Hashing.Same(recomputed, root), keys.Signing.Verify(keyId, root, signature));
    }

    public Task<CheckpointView?> CheckpointAsync(long id, CancellationToken ct) =>
        db.SingleAsync($"{CheckpointSelect} WHERE id = @id", new { id }, MapCheckpoint, ct);

    public async Task<CheckpointView> LatestCheckpointAsync(CancellationToken ct) =>
        await db.SingleAsync($"{CheckpointSelect} ORDER BY id DESC LIMIT 1", null, MapCheckpoint, ct)
        ?? throw ApiProblem.NotFound("checkpoint_not_found", "No checkpoint has been made yet.");

    public async Task<Paged<CheckpointView>> CheckpointsAsync(int? page, int? pageSize, CancellationToken ct)
    {
        var (p, size, offset, fetch) = Paging.Of(page, pageSize);
        var rows = await db.QueryAsync($"{CheckpointSelect} ORDER BY id DESC LIMIT @fetch OFFSET @offset", new { fetch, offset }, MapCheckpoint, ct);
        return Paging.Make(rows, p, size);
    }

    /// <summary>When the last checkpoint was made (the daily worker uses this to avoid making two).</summary>
    public Task<DateTimeOffset?> LastCheckpointAtAsync(CancellationToken ct) =>
        db.ScalarAsync<DateTimeOffset?>("SELECT max(created_at) FROM social.checkpoints", null, ct);
}
