using System.Security.Cryptography;

namespace Touchline.Social.Core.Integrity;

/// <summary>A signature and the id of the key that made it.</summary>
public sealed record Signature(string KeyId, byte[] Bytes);

/// <summary>A public key anyone can use to check signatures (GET /api/v1/social/integrity/keys).</summary>
/// <param name="Spki">SubjectPublicKeyInfo, base64 (what a PEM "PUBLIC KEY" block holds).</param>
/// <param name="X">JWK x coordinate, base64url.</param>
/// <param name="Y">JWK y coordinate, base64url.</param>
public sealed record PublicKeyInfo(string KeyId, string Algorithm, string Curve, string Spki, string X, string Y, bool Active);

/// <summary>
/// The service's ECDSA P-256 signing keys. One key signs new records (the active key); older keys stay in the
/// ring, with or without their private half, so records they signed can still be checked after a rotation.
/// Signatures are 64 bytes (IEEE P1363: r || s), over SHA-256.
/// The private keys come from the environment (Railway variables), never from the database: someone who can
/// edit the database still can't produce a valid signature.
/// </summary>
public sealed class SigningKeyRing : IDisposable
{
    public const string Algorithm = "ES256";
    public const string Curve = "P-256";
    public const int SignatureLength = 64;

    private readonly Dictionary<string, ECDsa> _keys;
    private readonly ECDsa _active;

    public SigningKeyRing(string activeKeyId, IReadOnlyDictionary<string, ECDsa> keys)
    {
        if (!keys.TryGetValue(activeKeyId, out var active))
            throw new ArgumentException($"The active signing key '{activeKeyId}' isn't in the key ring.", nameof(activeKeyId));
        if (!HasPrivateKey(active))
            throw new ArgumentException($"The active signing key '{activeKeyId}' has no private key.", nameof(activeKeyId));
        foreach (var (id, key) in keys)
        {
            if (!IsP256(key))
                throw new ArgumentException($"Signing key '{id}' must be ECDSA P-256.", nameof(keys));
        }
        _keys = new Dictionary<string, ECDsa>(keys, StringComparer.Ordinal);
        _active = active;
        ActiveKeyId = activeKeyId;
    }

    public string ActiveKeyId { get; }

    /// <summary>Builds the ring from PEM text. A key without an id gets one derived from its public key.</summary>
    public static SigningKeyRing FromPem(IEnumerable<(string? Id, string Pem)> keys, string? activeKeyId)
    {
        var ring = new Dictionary<string, ECDsa>(StringComparer.Ordinal);
        string? first = null;
        foreach (var (id, pem) in keys)
        {
            var key = ECDsa.Create();
            try
            {
                key.ImportFromPem(pem);
            }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException)
            {
                key.Dispose();
                throw new ArgumentException($"Signing key '{id ?? "(no id)"}' isn't a valid ECDSA PEM key.", ex);
            }
            var keyId = string.IsNullOrWhiteSpace(id) ? DeriveKeyId(key) : id.Trim();
            if (!ring.TryAdd(keyId, key))
            {
                key.Dispose();
                throw new ArgumentException($"Signing key id '{keyId}' appears twice.");
            }
            if (first is null && HasPrivateKey(key)) first = keyId;
        }
        if (ring.Count == 0) throw new ArgumentException("No signing keys were given.");
        return new SigningKeyRing(activeKeyId ?? first ?? throw new ArgumentException("No signing key has a private key."), ring);
    }

    /// <summary>A throwaway key for local development and tests. Never used in Staging or Production.</summary>
    public static SigningKeyRing CreateEphemeral()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var id = DeriveKeyId(key);
        return new SigningKeyRing(id, new Dictionary<string, ECDsa> { [id] = key });
    }

    /// <summary>"k-" plus the first 16 hex digits of the SHA-256 of the public key.</summary>
    public static string DeriveKeyId(ECDsa key) =>
        "k-" + Hashing.ToHex(Hashing.Sha256(key.ExportSubjectPublicKeyInfo()))[..16];

    public Signature Sign(ReadOnlySpan<byte> data) =>
        new(ActiveKeyId, _active.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    /// <summary>False for an unknown key id or a wrong signature; never throws for bad input.</summary>
    public bool Verify(string keyId, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != SignatureLength || !_keys.TryGetValue(keyId, out var key)) return false;
        try
        {
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public bool Knows(string keyId) => _keys.ContainsKey(keyId);

    public IReadOnlyList<PublicKeyInfo> PublicKeys() =>
        _keys.Select(kv =>
        {
            var p = kv.Value.ExportParameters(includePrivateParameters: false);
            return new PublicKeyInfo(
                kv.Key, Algorithm, Curve,
                Convert.ToBase64String(kv.Value.ExportSubjectPublicKeyInfo()),
                Base64Url(p.Q.X!), Base64Url(p.Q.Y!),
                kv.Key == ActiveKeyId);
        })
        .OrderByDescending(k => k.Active).ThenBy(k => k.KeyId, StringComparer.Ordinal)
        .ToList();

    public void Dispose()
    {
        foreach (var key in _keys.Values) key.Dispose();
    }

    /// <summary>
    /// The NIST P-256 curve specifically. A key size of 256 alone isn't enough: brainpoolP256r1 and secp256k1 are
    /// also 256-bit, and verifiers using the published "crv": "P-256" would reject their signatures.
    /// </summary>
    private static bool IsP256(ECDsa key)
    {
        if (key.KeySize != 256) return false;
        var curve = key.ExportParameters(includePrivateParameters: false).Curve;
        if (!curve.IsNamed) return false;
        return curve.Oid.Value == "1.2.840.10045.3.1.7"
            || curve.Oid.FriendlyName is "nistP256" or "ECDSA_P256" or "secp256r1" or "prime256v1";
    }

    private static bool HasPrivateKey(ECDsa key)
    {
        try
        {
            return key.ExportParameters(includePrivateParameters: true).D is { Length: > 0 };
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
