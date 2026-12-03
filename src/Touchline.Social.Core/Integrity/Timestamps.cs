using System.Globalization;

namespace Touchline.Social.Core.Integrity;

/// <summary>
/// One timestamp format for everything that is hashed. Postgres timestamptz keeps microseconds, so a time is
/// truncated to whole microseconds before it is hashed or stored; the value read back is then identical and
/// the hash can be recomputed exactly.
/// </summary>
public static class Timestamps
{
    private const long TicksPerMicrosecond = TimeSpan.TicksPerMillisecond / 1000;

    /// <summary>The current UTC time, truncated to microseconds.</summary>
    public static DateTimeOffset Now(TimeProvider time) => Truncate(time.GetUtcNow());

    public static DateTimeOffset Truncate(DateTimeOffset value)
    {
        var utc = value.ToUniversalTime();
        return new DateTimeOffset(utc.Ticks - utc.Ticks % TicksPerMicrosecond, TimeSpan.Zero);
    }

    /// <summary>ISO 8601, UTC, always six fractional digits: 2026-11-28T13:05:00.000000Z.</summary>
    public static string Format(DateTimeOffset value) =>
        Truncate(value).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
}
