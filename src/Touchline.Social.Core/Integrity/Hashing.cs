using System.Security.Cryptography;

namespace Touchline.Social.Core.Integrity;

public static class Hashing
{
    public const int HashLength = 32;

    /// <summary>The prev_hash of the first entry in every chain.</summary>
    public static readonly byte[] ZeroHash = new byte[HashLength];

    public static byte[] Sha256(ReadOnlySpan<byte> data) => SHA256.HashData(data);

    public static string ToHex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    /// <summary>Compares in constant time, so a timing difference never reveals how much of a hash matched.</summary>
    public static bool Same(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => CryptographicOperations.FixedTimeEquals(a, b);
}
