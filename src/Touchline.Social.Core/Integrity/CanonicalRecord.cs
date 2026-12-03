using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Touchline.Social.Core.Integrity;

/// <summary>
/// The exact bytes that get hashed for a published record. Fields are written in a fixed order, each with
/// its length in bytes, so two different records can never produce the same bytes ("ab"+"c" vs "a"+"bc"),
/// and null is distinct from an empty string. Any change to a field changes the hash.
/// <code>
/// touchline-social/v1
/// type=post
/// id=5:12345
/// body=11:Hello there
/// parent_id=~
/// </code>
/// </summary>
public sealed partial class CanonicalRecord
{
    public const string Version = "touchline-social/v1";

    private readonly List<(string Name, string? Value)> _fields = [];
    private readonly HashSet<string> _names = [];

    public CanonicalRecord(string recordType)
    {
        if (!NamePattern().IsMatch(recordType))
            throw new ArgumentException($"Record type '{recordType}' must be lowercase letters and underscores.", nameof(recordType));
        RecordType = recordType;
    }

    public string RecordType { get; }

    public CanonicalRecord Add(string name, string? value)
    {
        if (!NamePattern().IsMatch(name))
            throw new ArgumentException($"Field name '{name}' must be lowercase letters and underscores.", nameof(name));
        if (!_names.Add(name))
            throw new ArgumentException($"Field '{name}' was added twice.", nameof(name));
        _fields.Add((name, value));
        return this;
    }

    public CanonicalRecord Add(string name, long? value) => Add(name, value?.ToString(CultureInfo.InvariantCulture));

    public CanonicalRecord Add(string name, DateTimeOffset value) => Add(name, Timestamps.Format(value));

    public CanonicalRecord Add(string name, DateTimeOffset? value) => Add(name, value is null ? null : Timestamps.Format(value.Value));

    /// <summary>Key/value pairs (such as a Call's parameters), sorted by key so their order never matters.</summary>
    public CanonicalRecord Add(string name, IReadOnlyDictionary<string, string> pairs)
    {
        var sb = new StringBuilder();
        foreach (var (key, value) in pairs.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            sb.Append(Encoding.UTF8.GetByteCount(key)).Append(':').Append(key)
              .Append(Encoding.UTF8.GetByteCount(value)).Append(':').Append(value).Append(';');
        }
        return Add(name, sb.ToString());
    }

    public byte[] ToBytes()
    {
        var sb = new StringBuilder();
        sb.Append(Version).Append('\n');
        sb.Append("type=").Append(RecordType).Append('\n');
        foreach (var (name, value) in _fields)
        {
            sb.Append(name).Append('=');
            if (value is null)
            {
                sb.Append('~');
            }
            else
            {
                sb.Append(Encoding.UTF8.GetByteCount(value)).Append(':').Append(value);
            }
            sb.Append('\n');
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>SHA-256 of <see cref="ToBytes"/>.</summary>
    public byte[] Hash() => Hashing.Sha256(ToBytes());

    [GeneratedRegex("^[a-z][a-z_]*$")]
    private static partial Regex NamePattern();
}
