using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>The "Integrity" configuration section (docs/integrity.md). Values are secrets: never log them.</summary>
public sealed class IntegrityOptions
{
    public const string SectionName = "Social:Integrity";

    /// <summary>ECDSA P-256 keys. The active one needs PrivateKeyPem; older ones may have only PublicKeyPem.</summary>
    public List<SigningKeyOption> SigningKeys { get; set; } = [];
    public string? ActiveSigningKeyId { get; set; }

    /// <summary>AES-256-GCM keys for private fields (base64, 32 bytes).</summary>
    public List<EncryptionKeyOption> EncryptionKeys { get; set; } = [];
    public string? ActiveEncryptionKeyId { get; set; }

    /// <summary>HMAC-SHA256 key for lookups (base64, 32 bytes). Never rotated.</summary>
    public string? LookupKey { get; set; }
}

public sealed class SigningKeyOption
{
    public string? Id { get; set; }
    public string? PrivateKeyPem { get; set; }
    public string? PublicKeyPem { get; set; }
}

public sealed class EncryptionKeyOption
{
    public string? Id { get; set; }
    public string? Key { get; set; }
}

/// <summary>
/// The service's signing key ring and field encryptor, built once at startup from configuration. Without
/// configured keys, a throwaway key is generated, but only in Development and Testing; Staging and Production
/// refuse to start (SocialStartupValidation). Error messages name the setting, never its value.
/// </summary>
public sealed class IntegrityKeys : IDisposable
{
    private IntegrityKeys(SigningKeyRing signing, FieldEncryptor encryption, bool ephemeral)
    {
        Signing = signing;
        Encryption = encryption;
        IsEphemeral = ephemeral;
    }

    public SigningKeyRing Signing { get; }
    public FieldEncryptor Encryption { get; }

    /// <summary>True when the keys were generated at startup (Development and Testing only).</summary>
    public bool IsEphemeral { get; }

    public static bool EphemeralAllowed(IHostEnvironment env) => env.IsDevelopment() || env.IsEnvironment("Testing");

    public static IntegrityKeys Create(IntegrityOptions options, IHostEnvironment env, ILogger? logger = null)
    {
        var hasSigning = options.SigningKeys.Any(k => !string.IsNullOrWhiteSpace(k.PrivateKeyPem) || !string.IsNullOrWhiteSpace(k.PublicKeyPem));
        var hasEncryption = options.EncryptionKeys.Any(k => !string.IsNullOrWhiteSpace(k.Key));
        if (!hasSigning || !hasEncryption)
        {
            if (!EphemeralAllowed(env))
            {
                throw new InvalidOperationException(
                    $"Integrity keys are not configured. A throwaway key is allowed only in Development and Testing, not {env.EnvironmentName}.");
            }
            logger?.LogWarning("Integrity: no {Missing} configured; using throwaway keys generated at startup ({Environment} only). " +
                "Signatures made now won't verify after a restart.", !hasSigning ? "signing keys" : "encryption keys", env.EnvironmentName);
        }

        var signing = hasSigning ? BuildRing(options) : SigningKeyRing.CreateEphemeral();
        var encryption = hasEncryption ? BuildEncryptor(options) : FieldEncryptor.CreateEphemeral();
        return new IntegrityKeys(signing, encryption, !hasSigning || !hasEncryption);
    }

    /// <summary>Every configuration problem, by setting name (SocialStartupValidation uses this). Empty when usable.</summary>
    public static IReadOnlyList<string> Problems(IntegrityOptions options)
    {
        var problems = new List<string>();
        try
        {
            using var ring = BuildRing(options);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            problems.Add("Social:Integrity:SigningKeys: " + ex.Message);
        }
        try
        {
            BuildEncryptor(options);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            problems.Add("Social:Integrity:EncryptionKeys / LookupKey: " + ex.Message);
        }
        return problems;
    }

    private static SigningKeyRing BuildRing(IntegrityOptions options)
    {
        var keys = options.SigningKeys
            .Where(k => !string.IsNullOrWhiteSpace(k.PrivateKeyPem) || !string.IsNullOrWhiteSpace(k.PublicKeyPem))
            .Select(k => (string.IsNullOrWhiteSpace(k.Id) ? null : k.Id, Pem(k.PrivateKeyPem ?? k.PublicKeyPem!)))
            .ToList();
        if (keys.Count == 0) throw new InvalidOperationException("no signing key is configured.");
        return SigningKeyRing.FromPem(keys, string.IsNullOrWhiteSpace(options.ActiveSigningKeyId) ? null : options.ActiveSigningKeyId.Trim());
    }

    private static FieldEncryptor BuildEncryptor(IntegrityOptions options)
    {
        var keys = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var k in options.EncryptionKeys.Where(k => !string.IsNullOrWhiteSpace(k.Key)))
        {
            var id = string.IsNullOrWhiteSpace(k.Id) ? throw new ArgumentException("every encryption key needs an Id.") : k.Id.Trim();
            if (!keys.TryAdd(id, Base64Key(k.Key!, $"encryption key '{id}'"))) throw new ArgumentException($"encryption key id '{id}' appears twice.");
        }
        if (keys.Count == 0) throw new InvalidOperationException("no encryption key is configured.");
        if (string.IsNullOrWhiteSpace(options.LookupKey)) throw new InvalidOperationException("Social:Integrity:LookupKey is not set.");
        var active = string.IsNullOrWhiteSpace(options.ActiveEncryptionKeyId) ? keys.Keys.First() : options.ActiveEncryptionKeyId.Trim();
        return new FieldEncryptor(keys, active, Base64Key(options.LookupKey, "the lookup key"));
    }

    private static byte[] Base64Key(string value, string what)
    {
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(value.Trim());
        }
        catch (FormatException)
        {
            throw new ArgumentException($"{what} isn't valid base64.");
        }
        if (bytes.Length != FieldEncryptor.KeyLength) throw new ArgumentException($"{what} must be {FieldEncryptor.KeyLength} bytes.");
        return bytes;
    }

    /// <summary>Hosting variables often hold a PEM on one line with literal "\n"; turn those back into line breaks.</summary>
    private static string Pem(string value) => value.Replace("\\n", "\n").Trim();

    public void Dispose() => Signing.Dispose();
}
