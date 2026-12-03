using System.Security.Cryptography;
using Touchline.Social.Core.Integrity;

// Prints a new ECDSA P-256 signing key and new 32-byte encryption and lookup keys, as KEY=VALUE lines for .env or
// the Railway variables (docs/social/integrity.md, "Keys"). The output is secret: paste it into the password manager and
// the host, never into the repo, a ticket or a chat. Equivalent openssl commands:
//   openssl ecparam -name prime256v1 -genkey -noout | openssl pkcs8 -topk8 -nocrypt     (signing key, PKCS#8 PEM)
//   openssl rand -base64 32                                                             (encryption key, lookup key)
//
// Usage: dotnet run --project tools/Touchline.Social.KeyGen [-- --signing-only | --encryption-only]
var mode = args.FirstOrDefault() ?? "";
var stamp = DateTime.UtcNow.ToString("yyyy-MM");

if (mode != "--encryption-only")
{
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var id = $"k-{stamp}-{SigningKeyRing.DeriveKeyId(key)[2..10]}";
    // One line with literal \n: .env values are single-line, and IntegrityKeys turns "\n" back into line breaks.
    var pem = key.ExportPkcs8PrivateKeyPem().Replace("\r", "").Replace("\n", "\\n");
    Console.WriteLine("# Signing key (ECDSA P-256). Keep the old key's PublicKeyPem configured after rotating, so old records still verify.");
    Console.WriteLine($"Social__Integrity__SigningKeys__0__Id={id}");
    Console.WriteLine($"Social__Integrity__SigningKeys__0__PrivateKeyPem=\"{pem}\"");
    Console.WriteLine($"Social__Integrity__ActiveSigningKeyId={id}");
    Console.WriteLine("# Public half (safe to share; also served at GET /api/v1/social/integrity/keys):");
    foreach (var line in key.ExportSubjectPublicKeyInfoPem().Split('\n')) Console.WriteLine("#   " + line.TrimEnd('\r'));
    Console.WriteLine();
}

if (mode != "--signing-only")
{
    var encId = $"e-{stamp}";
    Console.WriteLine("# Field encryption key (AES-256-GCM). Rotate by adding a new key and making it active; keep the old one.");
    Console.WriteLine($"Social__Integrity__EncryptionKeys__0__Id={encId}");
    Console.WriteLine($"Social__Integrity__EncryptionKeys__0__Key={Convert.ToBase64String(RandomNumberGenerator.GetBytes(FieldEncryptor.KeyLength))}");
    Console.WriteLine($"Social__Integrity__ActiveEncryptionKeyId={encId}");
    Console.WriteLine("# Lookup key (HMAC-SHA256). Set once and NEVER rotate: duplicate-report checks depend on it.");
    Console.WriteLine($"Social__Integrity__LookupKey={Convert.ToBase64String(RandomNumberGenerator.GetBytes(FieldEncryptor.KeyLength))}");
}
