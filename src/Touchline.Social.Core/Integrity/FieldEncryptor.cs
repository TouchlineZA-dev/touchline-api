using System.Security.Cryptography;
using System.Text;

namespace Touchline.Social.Core.Integrity;

/// <summary>
/// Encrypts private values before they reach the database (who filed a report, a report's note), with
/// AES-256-GCM. GCM also authenticates: a ciphertext that was changed, or moved to another row, fails to
/// decrypt instead of decrypting to something else. The context string (e.g. "report:reporter") is bound
/// in as associated data for that reason.
/// Format: [version 1][key id length][key id][nonce 12][tag 16][ciphertext].
/// Keys come from the environment and can rotate: new values use the active key, old keys still decrypt.
/// </summary>
public sealed class FieldEncryptor
{
    private const byte FormatVersion = 1;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    public const int KeyLength = 32;

    private readonly IReadOnlyDictionary<string, byte[]> _keys;
    private readonly byte[] _lookupKey;

    /// <param name="keys">Key id to 32-byte key.</param>
    /// <param name="activeKeyId">The key new values are encrypted with.</param>
    /// <param name="lookupKey">A separate 32-byte key for <see cref="Lookup"/>. It must never rotate, or lookups stop matching.</param>
    public FieldEncryptor(IReadOnlyDictionary<string, byte[]> keys, string activeKeyId, byte[] lookupKey)
    {
        foreach (var (id, key) in keys)
        {
            if (key.Length != KeyLength) throw new ArgumentException($"Encryption key '{id}' must be 32 bytes.", nameof(keys));
            if (id.Length is 0 or > 64 || Encoding.UTF8.GetByteCount(id) > 64)
                throw new ArgumentException("Encryption key ids must be 1-64 bytes.", nameof(keys));
        }
        if (!keys.ContainsKey(activeKeyId)) throw new ArgumentException($"The active encryption key '{activeKeyId}' isn't configured.", nameof(activeKeyId));
        if (lookupKey.Length != KeyLength) throw new ArgumentException("The lookup key must be 32 bytes.", nameof(lookupKey));
        _keys = keys;
        ActiveKeyId = activeKeyId;
        _lookupKey = lookupKey;
    }

    public string ActiveKeyId { get; }

    /// <summary>Random keys for local development and tests.</summary>
    public static FieldEncryptor CreateEphemeral() =>
        new(new Dictionary<string, byte[]> { ["dev"] = RandomNumberGenerator.GetBytes(KeyLength) }, "dev", RandomNumberGenerator.GetBytes(KeyLength));

    public byte[] Encrypt(string plaintext, string context)
    {
        var keyId = Encoding.UTF8.GetBytes(ActiveKeyId);
        var plain = Encoding.UTF8.GetBytes(plaintext);
        var output = new byte[2 + keyId.Length + NonceLength + TagLength + plain.Length];
        output[0] = FormatVersion;
        output[1] = (byte)keyId.Length;
        keyId.CopyTo(output, 2);
        var offset = 2 + keyId.Length;
        var nonce = output.AsSpan(offset, NonceLength);
        RandomNumberGenerator.Fill(nonce);
        var tag = output.AsSpan(offset + NonceLength, TagLength);
        var cipher = output.AsSpan(offset + NonceLength + TagLength);

        using var aes = new AesGcm(_keys[ActiveKeyId], TagLength);
        aes.Encrypt(nonce, plain, cipher, tag, Encoding.UTF8.GetBytes(context));
        return output;
    }

    /// <exception cref="CryptographicException">Wrong key, wrong context, or the value was changed.</exception>
    public string Decrypt(byte[] value, string context)
    {
        if (value.Length < 2 || value[0] != FormatVersion) throw new CryptographicException("Unknown encrypted value format.");
        var idLength = value[1];
        var offset = 2 + idLength;
        if (value.Length < offset + NonceLength + TagLength) throw new CryptographicException("Encrypted value is too short.");
        var keyId = Encoding.UTF8.GetString(value, 2, idLength);
        if (!_keys.TryGetValue(keyId, out var key)) throw new CryptographicException($"Encryption key '{keyId}' isn't configured.");

        var nonce = value.AsSpan(offset, NonceLength);
        var tag = value.AsSpan(offset + NonceLength, TagLength);
        var cipher = value.AsSpan(offset + NonceLength + TagLength);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, TagLength);
        aes.Decrypt(nonce, cipher, tag, plain, Encoding.UTF8.GetBytes(context));
        return Encoding.UTF8.GetString(plain);
    }

    /// <summary>
    /// A keyed fingerprint (HMAC-SHA256) for matching a value without storing it, e.g. "has this person
    /// already reported this post?". Without the lookup key it can't be reversed or guessed from a user id.
    /// </summary>
    public byte[] Lookup(string purpose, string value) =>
        HMACSHA256.HashData(_lookupKey, Encoding.UTF8.GetBytes(purpose + "\n" + value));
}
