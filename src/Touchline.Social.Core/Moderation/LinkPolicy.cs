using System.Net;
using System.Text.RegularExpressions;

namespace Touchline.Social.Core.Moderation;

/// <summary>A link rule from the term sheet (social.link_rules).</summary>
public sealed record LinkRule(long Id, string Domain, bool Allow, LinkMatch Match, string? Category = null);

public enum LinkMatch
{
    /// <summary>The domain and all its subdomains.</summary>
    Domain,
    /// <summary>A top-level domain (the last label, or a suffix such as gov.za).</summary>
    Tld,
    /// <summary>IP-address hosts.</summary>
    Ip,
}

/// <summary>A link found in text: where it is, and its host (lower case, no port).</summary>
public sealed record FoundLink(int Start, int Length, string Text, string Host, bool IsIp);

public enum LinkVerdict
{
    Allowed,
    /// <summary>Refused without a strike: unknown site, shortener, IP address, or a block-listed domain.</summary>
    NotAllowed,
    /// <summary>Refused with a strike: an adult top-level domain, or a block rule in the sheet's "adult" category.</summary>
    Strike,
}

/// <summary>
/// Links in user text: http(s) URLs, www.* and bare domains (example.co.za). A link is allowed only when its host or one
/// of its parent domains is an approved allow rule. IP-address hosts, block-rule domains (with their subdomains) and
/// blocked top-level domains are always refused; the adult top-level domains (.xxx, .porn, .sex, .adult) earn a strike.
/// </summary>
public sealed partial class LinkPolicy
{
    /// <summary>Top-level domains that are always blocked with a strike, whatever the sheet says.</summary>
    public static readonly IReadOnlySet<string> AdultTlds = new HashSet<string>(StringComparer.Ordinal) { "xxx", "porn", "sex", "adult" };

    /// <summary>Generic top-level domains recognised in bare domains (every two-letter country code is recognised too).</summary>
    private static readonly HashSet<string> KnownTlds = new(StringComparer.Ordinal)
    {
        "com", "net", "org", "info", "biz", "edu", "gov", "mil", "int", "io", "co", "app", "dev", "news", "tv", "me", "ly", "gl", "gg",
        "xyz", "online", "site", "live", "sport", "sports", "football", "soccer", "club", "bet", "blog", "media", "link", "click", "top",
        "shop", "store", "tech", "world", "today", "fun", "page", "wiki", "africa", "joburg", "capetown", "durban", "art",
        "xxx", "porn", "sex", "adult", "vip", "win", "fans", "team", "games", "casino", "poker", "fm", "am", "to",
    };

    private readonly HashSet<string> _allowDomains = new(StringComparer.Ordinal);
    private readonly HashSet<string> _blockDomains = new(StringComparer.Ordinal);
    private readonly HashSet<string> _allowTlds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _blockTlds = new(StringComparer.Ordinal);
    // Block rules in the sheet's "adult" category: refused with a strike, like the built-in adult top-level domains.
    private readonly HashSet<string> _strike = new(StringComparer.Ordinal);

    public LinkPolicy(IEnumerable<LinkRule> rules)
    {
        foreach (var rule in rules)
        {
            var domain = rule.Domain.Trim().TrimStart('.').ToLowerInvariant();
            if (!rule.Allow && rule.Match != LinkMatch.Ip && string.Equals(rule.Category?.Trim(), "adult", StringComparison.OrdinalIgnoreCase))
            {
                _strike.Add(domain);
            }
            switch (rule.Match)
            {
                case LinkMatch.Domain: (rule.Allow ? _allowDomains : _blockDomains).Add(domain); break;
                case LinkMatch.Tld: (rule.Allow ? _allowTlds : _blockTlds).Add(domain); break;
                case LinkMatch.Ip: break;   // IP-address hosts are always refused; a rule can't change that.
            }
        }
    }

    /// <summary>Every link in <paramref name="text"/>, left to right.</summary>
    public IReadOnlyList<FoundLink> Find(string text)
    {
        var links = new List<FoundLink>();
        if (string.IsNullOrEmpty(text)) return links;
        foreach (Match m in Candidates().Matches(text))
        {
            var value = m.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '}', '"', '\'');
            if (value.Length == 0) continue;
            if (m.Index > 0 && text[m.Index - 1] == '@') continue;   // an email address, not a link
            if (HostOf(value) is not { } host) continue;
            var isIp = IsIpHost(host);
            var hasScheme = value.Contains("://", StringComparison.Ordinal) || value.StartsWith("www.", StringComparison.OrdinalIgnoreCase);
            if (!isIp && !hasScheme && !LooksLikeDomain(host)) continue;   // "e.g." or "3.5" isn't a link
            if (isIp && !hasScheme && !host.Contains('.', StringComparison.Ordinal)) continue;
            links.Add(new FoundLink(m.Index, value.Length, value, host, isIp));
        }
        return links;
    }

    /// <summary>What happens to a link to <paramref name="host"/>.</summary>
    public LinkVerdict Evaluate(FoundLink link)
    {
        if (link.IsIp) return LinkVerdict.NotAllowed;
        var host = link.Host;
        var tld = host[(host.LastIndexOf('.') + 1)..];
        if (AdultTlds.Contains(tld)) return LinkVerdict.Strike;
        foreach (var suffix in Suffixes(host))
        {
            if (_strike.Contains(suffix)) return LinkVerdict.Strike;
        }
        foreach (var suffix in Suffixes(host))
        {
            if (_blockTlds.Contains(suffix) || _blockDomains.Contains(suffix)) return LinkVerdict.NotAllowed;
        }
        foreach (var suffix in Suffixes(host))
        {
            if (_allowDomains.Contains(suffix) || _allowTlds.Contains(suffix)) return LinkVerdict.Allowed;
        }
        return LinkVerdict.NotAllowed;
    }

    /// <summary>The host and each parent domain: a.b.example.co.za, b.example.co.za, example.co.za, co.za, za.</summary>
    public static IEnumerable<string> Suffixes(string host)
    {
        var current = host;
        while (true)
        {
            yield return current;
            var dot = current.IndexOf('.', StringComparison.Ordinal);
            if (dot < 0) yield break;
            current = current[(dot + 1)..];
        }
    }

    /// <summary>The lower-case host of a URL, www.* or bare domain (no scheme, credentials, port or path); null if there isn't one.</summary>
    public static string? HostOf(string link)
    {
        var s = link.Trim();
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        var end = s.IndexOfAny(['/', '?', '#', '\\']);
        if (end >= 0) s = s[..end];
        var at = s.LastIndexOf('@');
        if (at >= 0) s = s[(at + 1)..];
        if (s.StartsWith('['))
        {
            var close = s.IndexOf(']', StringComparison.Ordinal);
            return close > 1 ? s[1..close].ToLowerInvariant() : null;   // IPv6 literal
        }
        var colon = s.LastIndexOf(':');
        if (colon >= 0) s = s[..colon];
        s = s.TrimEnd('.').ToLowerInvariant();
        return s.Length == 0 ? null : s;
    }

    public static bool IsIpHost(string host) =>
        IPAddress.TryParse(host, out var ip) && (host.Contains(':', StringComparison.Ordinal) || host.Count(c => c == '.') == 3) && ip is not null;

    private static bool LooksLikeDomain(string host)
    {
        var labels = host.Split('.');
        if (labels.Length < 2 || labels.Any(l => l.Length == 0 || l.Length > 63)) return false;
        var tld = labels[^1];
        if (!tld.All(char.IsAsciiLetterLower)) return false;
        return tld.Length == 2 || KnownTlds.Contains(tld);
    }

    // URLs with a scheme, www.* hosts, bare domains (labels separated by dots ending in letters), and dotted IPv4 hosts.
    [GeneratedRegex(@"(?:https?://[^\s<>""]+)|(?:www\.[^\s<>""]+)|(?:(?<![\w.-])(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,24}(?::\d{1,5})?(?:/[^\s<>""]*)?)|(?:(?<![\w.])\d{1,3}(?:\.\d{1,3}){3}(?::\d{1,5})?(?:/[^\s<>""]*)?)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Candidates();
}
