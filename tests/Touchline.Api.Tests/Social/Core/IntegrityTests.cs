using System.Security.Cryptography;
using System.Text;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Tests.Social.Core;

public sealed class CanonicalRecordTests
{
    private static readonly DateTimeOffset T = new(2026, 11, 28, 13, 5, 0, TimeSpan.Zero);

    [Fact]
    public void Bytes_are_exactly_the_documented_format()
    {
        var bytes = new CanonicalRecord("post").Add("id", 12345).Add("body", "Hello there").Add("parent_id", (long?)null).ToBytes();
        Assert.Equal("touchline-social/v1\ntype=post\nid=5:12345\nbody=11:Hello there\nparent_id=~\n", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public void Lengths_are_bytes_not_characters()
    {
        var text = Encoding.UTF8.GetString(new CanonicalRecord("post").Add("body", "Siyabonga ⚽").ToBytes());
        Assert.Contains("body=13:Siyabonga ⚽", text);
    }

    [Fact]
    public void Same_record_always_gives_the_same_hash()
    {
        var a = Records.Post(1, 2, null, 3, "take", "Chiefs will win", T).Hash();
        var b = Records.Post(1, 2, null, 3, "take", "Chiefs will win", T).Hash();
        Assert.Equal(a, b);
        Assert.Equal(32, a.Length);
    }

    [Fact]
    public void Moving_text_between_fields_changes_the_hash()
    {
        var a = new CanonicalRecord("x").Add("a", "ab").Add("b", "c").Hash();
        var b = new CanonicalRecord("x").Add("a", "a").Add("b", "bc").Hash();
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void Null_and_empty_are_different()
    {
        Assert.NotEqual(new CanonicalRecord("x").Add("a", (string?)null).Hash(), new CanonicalRecord("x").Add("a", "").Hash());
    }

    [Fact]
    public void A_value_that_looks_like_the_format_cant_forge_another_field()
    {
        var injected = new CanonicalRecord("x").Add("a", "1\nb=1:2").Hash();
        var real = new CanonicalRecord("x").Add("a", "1").Add("b", "2").Hash();
        Assert.NotEqual(injected, real);
    }

    [Fact]
    public void Parameters_are_sorted_so_their_order_never_matters()
    {
        var a = new CanonicalRecord("call").Add("params", new Dictionary<string, string> { ["pick"] = "over", ["line"] = "2.5" }).ToBytes();
        var b = new CanonicalRecord("call").Add("params", new Dictionary<string, string> { ["line"] = "2.5", ["pick"] = "over" }).ToBytes();
        Assert.Equal(a, b);
        Assert.Contains("params=25:4:line3:2.5;4:pick4:over;", Encoding.UTF8.GetString(a));
    }

    [Fact]
    public void Timestamps_are_microsecond_utc()
    {
        var withTicks = new DateTimeOffset(2026, 11, 28, 15, 5, 0, TimeSpan.FromHours(2)).AddTicks(1234567);
        Assert.Equal("2026-11-28T13:05:00.123456Z", Timestamps.Format(withTicks));
        Assert.Equal(Timestamps.Format(withTicks), Timestamps.Format(Timestamps.Truncate(withTicks)));
        Assert.Equal(0, Timestamps.Truncate(withTicks).Ticks % 10);
    }

    [Fact]
    public void Names_and_duplicates_are_checked()
    {
        Assert.Throws<ArgumentException>(() => new CanonicalRecord("Post"));
        Assert.Throws<ArgumentException>(() => new CanonicalRecord("post").Add("Body", "x"));
        Assert.Throws<ArgumentException>(() => new CanonicalRecord("post").Add("body", "x").Add("body", "y"));
    }

    public static IEnumerable<object[]> EveryRecordAndEveryFieldChange()
    {
        // Each pair: the original and the same record with one field changed. Every published field is inside the hash.
        var cases = new (string Name, Func<CanonicalRecord> A, Func<CanonicalRecord> B)[]
        {
            ("thread.id", () => Records.Thread(1, "match", "A v B", 7, null, null, null, T), () => Records.Thread(2, "match", "A v B", 7, null, null, null, T)),
            ("thread.kind", () => Records.Thread(1, "team", "A", null, 7, null, null, T), () => Records.Thread(1, "player", "A", null, 7, null, null, T)),
            ("thread.title", () => Records.Thread(1, "open", "A", null, null, null, 3, T), () => Records.Thread(1, "open", "B", null, null, null, 3, T)),
            ("thread.fixture", () => Records.Thread(1, "match", "A v B", 7, null, null, null, T), () => Records.Thread(1, "match", "A v B", 8, null, null, null, T)),
            ("thread.team", () => Records.Thread(1, "team", "A", null, 7, null, null, T), () => Records.Thread(1, "team", "A", null, 8, null, null, T)),
            ("thread.player", () => Records.Thread(1, "player", "A", null, null, 7, null, T), () => Records.Thread(1, "player", "A", null, null, 8, null, T)),
            ("thread.created_by", () => Records.Thread(1, "open", "A", null, null, null, 3, T), () => Records.Thread(1, "open", "A", null, null, null, 4, T)),
            ("thread.created_at", () => Records.Thread(1, "open", "A", null, null, null, 3, T), () => Records.Thread(1, "open", "A", null, null, null, 3, T.AddTicks(10))),
            ("post.id", () => Records.Post(1, 2, null, 3, "take", "x", T), () => Records.Post(9, 2, null, 3, "take", "x", T)),
            ("post.thread", () => Records.Post(1, 2, null, 3, "take", "x", T), () => Records.Post(1, 9, null, 3, "take", "x", T)),
            ("post.parent", () => Records.Post(1, 2, null, 3, "take", "x", T), () => Records.Post(1, 2, 5, 3, "take", "x", T)),
            ("post.author", () => Records.Post(1, 2, null, 3, "take", "x", T), () => Records.Post(1, 2, null, 9, "take", "x", T)),
            ("post.kind", () => Records.Post(1, 2, null, 3, "take", "x", T), () => Records.Post(1, 2, null, 3, "call", "x", T)),
            ("post.body", () => Records.Post(1, 2, null, 3, "take", "x", T), () => Records.Post(1, 2, null, 3, "take", "y", T)),
            ("post.created_at", () => Records.Post(1, 2, null, 3, "take", "x", T), () => Records.Post(1, 2, null, 3, "take", "x", T.AddSeconds(1))),
            ("revision.no", () => Records.PostRevision(1, 2, 1, 3, "x", T), () => Records.PostRevision(1, 2, 2, 3, "x", T)),
            ("revision.post", () => Records.PostRevision(1, 2, 1, 3, "x", T), () => Records.PostRevision(1, 9, 1, 3, "x", T)),
            ("revision.body", () => Records.PostRevision(1, 2, 1, 3, "x", T), () => Records.PostRevision(1, 2, 1, 3, "y", T)),
            ("call.params", () => Call(new() { ["pick"] = "home" }, 80), () => Call(new() { ["pick"] = "away" }, 80)),
            ("call.confidence", () => Call(new() { ["pick"] = "home" }, 80), () => Call(new() { ["pick"] = "home" }, 81)),
            ("call.locks_at", () => Records.Call(1, 2, 3, 4, "match_result", new Dictionary<string, string> { ["pick"] = "home" }, 80, T, T),
                () => Records.Call(1, 2, 3, 4, "match_result", new Dictionary<string, string> { ["pick"] = "home" }, 80, T.AddHours(1), T)),
            ("vote.side", () => Records.CallVote(1, 2, 3, "agree", T), () => Records.CallVote(1, 2, 3, "disagree", T)),
            ("vote.user", () => Records.CallVote(1, 2, 3, "agree", T), () => Records.CallVote(1, 2, 4, "agree", T)),
            ("message.body", () => Records.RoomMessage(1, 2, 3, "x", T), () => Records.RoomMessage(1, 2, 3, "y", T)),
            ("message.room", () => Records.RoomMessage(1, 2, 3, "x", T), () => Records.RoomMessage(1, 9, 3, "x", T)),
            ("mod.action", () => Records.ModAction(1, 2, "hide", "post", 3, "spam", T), () => Records.ModAction(1, 2, "unhide", "post", 3, "spam", T)),
            ("mod.target", () => Records.ModAction(1, 2, "hide", "post", 3, "spam", T), () => Records.ModAction(1, 2, "hide", "post", 4, "spam", T)),
            ("mod.reason", () => Records.ModAction(1, 2, "hide", "post", 3, "spam", T), () => Records.ModAction(1, 2, "hide", "post", 3, "abuse", T)),
        };
        return cases.Select(c => new object[] { c.Name, c.A, c.B });

        static CanonicalRecord Call(Dictionary<string, string> p, int confidence) =>
            Records.Call(1, 2, 3, 4, "match_result", p, confidence, T.AddDays(1), T);
    }

    [Theory]
    [MemberData(nameof(EveryRecordAndEveryFieldChange))]
    public void Any_field_change_changes_the_hash(string field, Func<CanonicalRecord> original, Func<CanonicalRecord> changed)
    {
        Assert.False(original().Hash().AsSpan().SequenceEqual(changed().Hash()), field);
    }
}

public sealed class SigningKeyRingTests
{
    private static readonly byte[] Data = SHA256.HashData("entry"u8);

    [Fact]
    public void Signs_and_verifies_with_64_byte_signatures()
    {
        using var ring = SigningKeyRing.CreateEphemeral();
        var sig = ring.Sign(Data);
        Assert.Equal(64, sig.Bytes.Length);
        Assert.Equal(ring.ActiveKeyId, sig.KeyId);
        Assert.True(ring.Verify(sig.KeyId, Data, sig.Bytes));
    }

    [Fact]
    public void Tampered_data_or_signature_fails()
    {
        using var ring = SigningKeyRing.CreateEphemeral();
        var sig = ring.Sign(Data);
        var otherData = (byte[])Data.Clone();
        otherData[0] ^= 1;
        var otherSig = (byte[])sig.Bytes.Clone();
        otherSig[10] ^= 1;
        Assert.False(ring.Verify(sig.KeyId, otherData, sig.Bytes));
        Assert.False(ring.Verify(sig.KeyId, Data, otherSig));
        Assert.False(ring.Verify(sig.KeyId, Data, sig.Bytes.AsSpan(0, 63)));
    }

    [Fact]
    public void A_different_key_or_unknown_key_id_fails()
    {
        using var ring = SigningKeyRing.CreateEphemeral();
        using var other = SigningKeyRing.CreateEphemeral();
        var sig = other.Sign(Data);
        Assert.False(ring.Verify(ring.ActiveKeyId, Data, sig.Bytes));
        Assert.False(ring.Verify(sig.KeyId, Data, sig.Bytes));
        Assert.False(ring.Knows(sig.KeyId));
    }

    [Fact]
    public void After_rotation_old_signatures_still_verify_with_only_the_old_public_key()
    {
        using var oldKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var newKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var before = SigningKeyRing.FromPem([("old", oldKey.ExportPkcs8PrivateKeyPem())], null);
        var oldSig = before.Sign(Data);

        using var after = SigningKeyRing.FromPem([("new", newKey.ExportPkcs8PrivateKeyPem()), ("old", oldKey.ExportSubjectPublicKeyInfoPem())], "new");
        Assert.Equal("new", after.ActiveKeyId);
        Assert.True(after.Verify("old", Data, oldSig.Bytes));
        Assert.Equal("new", after.Sign(Data).KeyId);
        var keys = after.PublicKeys();
        Assert.Equal(["new", "old"], keys.Select(k => k.KeyId));
        Assert.True(keys[0].Active);
        Assert.False(keys[1].Active);
    }

    [Fact]
    public void A_public_only_key_cant_be_active()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Throws<ArgumentException>(() => SigningKeyRing.FromPem([("a", key.ExportSubjectPublicKeyInfoPem())], "a"));
    }

    [Fact]
    public void Key_id_is_derived_from_the_public_key_when_not_configured()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var ring = SigningKeyRing.FromPem([(null, key.ExportPkcs8PrivateKeyPem())], null);
        Assert.Equal(SigningKeyRing.DeriveKeyId(key), ring.ActiveKeyId);
        Assert.Matches("^k-[0-9a-f]{16}$", ring.ActiveKeyId);
    }

    [Fact]
    public void Only_P256_keys_are_accepted()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<ArgumentException>(() => SigningKeyRing.FromPem([("a", p384.ExportPkcs8PrivateKeyPem())], null));
        Assert.Throws<ArgumentException>(() => SigningKeyRing.FromPem([("a", "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----")], null));
    }

    [Fact]
    public void Published_key_matches_the_signing_key()
    {
        using var ring = SigningKeyRing.CreateEphemeral();
        var info = ring.PublicKeys().Single();
        using var imported = ECDsa.Create();
        imported.ImportSubjectPublicKeyInfo(Convert.FromBase64String(info.Spki), out _);
        Assert.True(imported.VerifyData(Data, ring.Sign(Data).Bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        Assert.Equal(("ES256", "P-256"), (info.Algorithm, info.Curve));
        Assert.DoesNotContain('=', info.X);
    }
}

public sealed class FieldEncryptorTests
{
    private static byte[] Key() => RandomNumberGenerator.GetBytes(32);

    [Fact]
    public void Round_trip_and_random_nonce()
    {
        var enc = FieldEncryptor.CreateEphemeral();
        var a = enc.Encrypt("user:42", "report:reporter");
        var b = enc.Encrypt("user:42", "report:reporter");
        Assert.Equal("user:42", enc.Decrypt(a, "report:reporter"));
        Assert.NotEqual(a, b);
        Assert.DoesNotContain("user:42", Encoding.UTF8.GetString(a));
    }

    [Fact]
    public void Wrong_context_fails()
    {
        var enc = FieldEncryptor.CreateEphemeral();
        var value = enc.Encrypt("secret note", "report:note");
        Assert.ThrowsAny<CryptographicException>(() => enc.Decrypt(value, "report:reporter"));
    }

    [Fact]
    public void Any_tampered_byte_fails()
    {
        var enc = FieldEncryptor.CreateEphemeral();
        var value = enc.Encrypt("secret note", "report:note");
        for (var i = 2 + 3; i < value.Length; i++)   // after the format byte, id length and the "dev" key id
        {
            var copy = (byte[])value.Clone();
            copy[i] ^= 0x01;
            Assert.ThrowsAny<CryptographicException>(() => enc.Decrypt(copy, "report:note"));
        }
        Assert.ThrowsAny<CryptographicException>(() => enc.Decrypt([9, 0], "report:note"));
        Assert.ThrowsAny<CryptographicException>(() => enc.Decrypt(value[..20], "report:note"));
    }

    [Fact]
    public void Rotated_keys_still_decrypt_old_values()
    {
        var oldKey = Key();
        var lookup = Key();
        var before = new FieldEncryptor(new Dictionary<string, byte[]> { ["e1"] = oldKey }, "e1", lookup);
        var old = before.Encrypt("user:7", "report:reporter");

        var after = new FieldEncryptor(new Dictionary<string, byte[]> { ["e1"] = oldKey, ["e2"] = Key() }, "e2", lookup);
        Assert.Equal("user:7", after.Decrypt(old, "report:reporter"));
        var fresh = after.Encrypt("user:7", "report:reporter");
        Assert.Equal((byte)2, fresh[1]);
        Assert.Equal("e2", Encoding.UTF8.GetString(fresh, 2, 2));

        var withoutOld = new FieldEncryptor(new Dictionary<string, byte[]> { ["e2"] = Key() }, "e2", lookup);
        Assert.ThrowsAny<CryptographicException>(() => withoutOld.Decrypt(old, "report:reporter"));
    }

    [Fact]
    public void Lookup_is_stable_keyed_and_purpose_bound()
    {
        var lookup = Key();
        var a = new FieldEncryptor(new Dictionary<string, byte[]> { ["e1"] = Key() }, "e1", lookup);
        var b = new FieldEncryptor(new Dictionary<string, byte[]> { ["e9"] = Key() }, "e9", lookup);
        Assert.Equal(a.Lookup("report", "post:1:42"), b.Lookup("report", "post:1:42"));
        Assert.NotEqual(a.Lookup("report", "post:1:42"), a.Lookup("report", "post:1:43"));
        Assert.NotEqual(a.Lookup("report", "x"), a.Lookup("other", "x"));
        Assert.NotEqual(a.Lookup("report", "x"), FieldEncryptor.CreateEphemeral().Lookup("report", "x"));
        Assert.Equal(32, a.Lookup("report", "x").Length);
    }

    [Fact]
    public void Bad_keys_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new FieldEncryptor(new Dictionary<string, byte[]> { ["e1"] = new byte[16] }, "e1", Key()));
        Assert.Throws<ArgumentException>(() => new FieldEncryptor(new Dictionary<string, byte[]> { ["e1"] = Key() }, "e2", Key()));
        Assert.Throws<ArgumentException>(() => new FieldEncryptor(new Dictionary<string, byte[]> { ["e1"] = Key() }, "e1", new byte[8]));
    }
}

public sealed class ChainVerifierTests
{
    private static readonly DateTimeOffset T = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Builds a chain in memory exactly as LedgerWriter does.</summary>
    internal static List<StoredLedgerEntry> Chain(SigningKeyRing keys, string chain, int count, long firstSeq = 1)
    {
        var entries = new List<StoredLedgerEntry>();
        var prev = Hashing.ZeroHash;
        for (var i = 0; i < count; i++)
        {
            var record = Records.Post(100 + i, 1, null, 7, "take", $"post {i}", T.AddSeconds(i));
            entries.Add(Make(keys, chain, firstSeq + i * 3, 100 + i, record.Hash(), prev, T.AddSeconds(i)));
            prev = entries[^1].EntryHash;
        }
        return entries;
    }

    internal static StoredLedgerEntry Make(SigningKeyRing keys, string chain, long seq, long recordId, byte[] contentHash, byte[] prev, DateTimeOffset at)
    {
        var entryHash = new LedgerEntry(chain, "post", recordId, contentHash, prev, at).ComputeEntryHash();
        var sig = keys.Sign(entryHash);
        return new StoredLedgerEntry(seq, chain, "post", recordId, contentHash, prev, entryHash, sig.Bytes, sig.KeyId, at);
    }

    [Fact]
    public void An_intact_chain_verifies()
    {
        using var keys = SigningKeyRing.CreateEphemeral();
        var chain = Chain(keys, "thread:1", 5);
        var check = ChainVerifier.Verify("thread:1", chain, keys);
        Assert.True(check.Ok, check.Problem);
        Assert.Equal(5, check.EntriesChecked);
        Assert.Equal(Hashing.ToHex(chain[^1].EntryHash), check.HeadHash);
    }

    [Fact]
    public void A_changed_record_is_caught()
    {
        using var keys = SigningKeyRing.CreateEphemeral();
        var chain = Chain(keys, "thread:1", 5);
        chain[2] = chain[2] with { ContentHash = Records.Post(102, 1, null, 7, "take", "edited", T).Hash() };
        var check = ChainVerifier.Verify("thread:1", chain, keys);
        Assert.False(check.Ok);
        Assert.Equal(chain[2].Seq, check.FailedAtSeq);
        Assert.Equal(2, check.EntriesChecked);
    }

    [Fact]
    public void A_removed_entry_is_caught()
    {
        using var keys = SigningKeyRing.CreateEphemeral();
        var chain = Chain(keys, "thread:1", 5);
        var removedSeq = chain[3].Seq;
        chain.RemoveAt(2);
        var check = ChainVerifier.Verify("thread:1", chain, keys);
        Assert.False(check.Ok);
        Assert.Equal(removedSeq, check.FailedAtSeq);
        Assert.Contains("doesn't link", check.Problem);
    }

    [Fact]
    public void An_inserted_entry_is_caught()
    {
        using var keys = SigningKeyRing.CreateEphemeral();
        var chain = Chain(keys, "thread:1", 4);
        // A forged entry correctly signed and linked to entry 1, slipped in before entry 2: entry 2 no longer links.
        var forged = Make(keys, "thread:1", chain[1].Seq + 1, 999, Records.Post(999, 1, null, 8, "take", "forged", T).Hash(), chain[1].EntryHash, T);
        chain.Insert(2, forged);
        var check = ChainVerifier.Verify("thread:1", chain, keys);
        Assert.False(check.Ok);
        Assert.Equal(chain[3].Seq, check.FailedAtSeq);
    }

    [Fact]
    public void A_bad_signature_or_unknown_key_is_caught()
    {
        using var keys = SigningKeyRing.CreateEphemeral();
        using var other = SigningKeyRing.CreateEphemeral();
        var chain = Chain(keys, "room:3", 3);
        var bad = (byte[])chain[1].Signature.Clone();
        bad[0] ^= 1;
        var tampered = chain.ToList();
        tampered[1] = tampered[1] with { Signature = bad };
        Assert.Contains("signature", ChainVerifier.Verify("room:3", tampered, keys).Problem);

        var resigned = chain.ToList();
        var sig = other.Sign(resigned[1].EntryHash);
        resigned[1] = resigned[1] with { Signature = sig.Bytes, KeyId = sig.KeyId };
        Assert.Contains("unknown key", ChainVerifier.Verify("room:3", resigned, keys).Problem);
    }

    [Fact]
    public void A_changed_entry_field_is_caught_even_if_relinked()
    {
        using var keys = SigningKeyRing.CreateEphemeral();
        var chain = Chain(keys, "thread:1", 3);
        chain[1] = chain[1] with { CreatedAt = chain[1].CreatedAt.AddDays(-1) };   // backdated
        var check = ChainVerifier.Verify("thread:1", chain, keys);
        Assert.Contains("hash doesn't match", check.Problem);
    }

    [Fact]
    public void Verification_can_resume_from_a_known_entry()
    {
        using var keys = SigningKeyRing.CreateEphemeral();
        var chain = Chain(keys, "thread:1", 6);
        var check = ChainVerifier.Verify("thread:1", chain.Skip(3).ToList(), keys, chain[2].EntryHash);
        Assert.True(check.Ok, check.Problem);
        Assert.False(ChainVerifier.Verify("thread:1", chain.Skip(3).ToList(), keys).Ok);
        Assert.False(ChainVerifier.Verify("thread:2", chain, keys).Ok);
    }

    [Fact]
    public void VerifyRecord_checks_content_entry_and_signature()
    {
        using var keys = SigningKeyRing.CreateEphemeral();
        var record = Records.Post(100, 1, null, 7, "take", "post 0", T);
        var entry = Chain(keys, "thread:1", 1)[0];
        Assert.True(ChainVerifier.VerifyRecord(record, record.Hash(), entry, keys).Ok);

        var edited = Records.Post(100, 1, null, 7, "take", "post 0 (edited)", T);
        var r = ChainVerifier.VerifyRecord(edited, record.Hash(), entry, keys);
        Assert.False(r.ContentMatches);
        Assert.Contains("changed after publishing", r.Problem);

        var asCall = entry with { RecordType = "call" };
        Assert.False(ChainVerifier.VerifyRecord(record, record.Hash(), asCall, keys).ContentMatches);

        var badSig = entry with { Signature = new byte[64] };
        Assert.False(ChainVerifier.VerifyRecord(record, record.Hash(), badSig, keys).SignatureValid);
    }
}

public sealed class CheckpointTests
{
    [Fact]
    public void Root_hash_ignores_head_order_and_changes_with_any_head()
    {
        var t = new DateTimeOffset(2026, 11, 28, 1, 0, 0, TimeSpan.Zero);
        var a = new ChainHead("thread:1", 5, SHA256.HashData("a"u8));
        var b = new ChainHead("room:2", 9, SHA256.HashData("b"u8));
        Assert.Equal(Checkpoint.RootHash([a, b], 9, t), Checkpoint.RootHash([b, a], 9, t));
        Assert.NotEqual(Checkpoint.RootHash([a, b], 9, t), Checkpoint.RootHash([a, b with { Seq = 10 }], 9, t));
        Assert.NotEqual(Checkpoint.RootHash([a, b], 9, t), Checkpoint.RootHash([a], 9, t));
        Assert.NotEqual(Checkpoint.RootHash([a, b], 9, t), Checkpoint.RootHash([a, b], 9, t.AddSeconds(1)));
    }
}
