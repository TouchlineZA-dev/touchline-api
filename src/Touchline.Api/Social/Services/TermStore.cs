using Microsoft.Extensions.Options;
using Touchline.Api.Social.Data;
using Touchline.Social.Core.Moderation;

namespace Touchline.Api.Social.Services;

/// <summary>The "Moderation" section. The term list itself is never in configuration or in the repo: it's in the database.</summary>
public sealed class ModerationOptions
{
    public const string SectionName = "Social:Moderation";

    /// <summary>How often the term list and link rules are reloaded from the database.</summary>
    public int TermRefreshSeconds { get; set; } = 300;
}

/// <summary>The term list and link rules as loaded at one moment.</summary>
public sealed record LanguageSnapshot(WordFilter Words, LinkPolicy Links, int TermCount, int RuleCount, DateTimeOffset LoadedAt)
{
    public static LanguageSnapshot Empty(DateTimeOffset at) => new(new WordFilter([]), new LinkPolicy([]), 0, 0, at);
}

/// <summary>
/// Holds social.language_terms and social.link_rules in memory, reloaded every Moderation:TermRefreshSeconds (5 minutes).
/// If a reload fails, the last good copy stays in use and a warning is logged (counts only, never terms). Before
/// migration 004 is live, or with empty tables, the snapshot is empty and nothing is blocked.
/// </summary>
public sealed class TermStore(Db db, SchemaInfo schema, IOptions<ModerationOptions> options, TimeProvider time, ILogger<TermStore> logger)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LanguageSnapshot? _current;
    private DateTimeOffset _nextRefresh = DateTimeOffset.MinValue;

    private TimeSpan Interval => TimeSpan.FromSeconds(Math.Max(1, options.Value.TermRefreshSeconds));

    /// <summary>The current snapshot, reloading it first when it's due.</summary>
    public async Task<LanguageSnapshot> GetAsync(CancellationToken ct = default)
    {
        var current = _current;
        if (current is not null && time.GetUtcNow() < _nextRefresh) return current;
        return await RefreshAsync(force: false, ct);
    }

    /// <summary>Reloads now (tests, or right after an import), keeping the last good copy if it fails.</summary>
    public Task<LanguageSnapshot> RefreshAsync(CancellationToken ct = default) => RefreshAsync(force: true, ct);

    private async Task<LanguageSnapshot> RefreshAsync(bool force, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var now = time.GetUtcNow();
            if (!force && _current is not null && now < _nextRefresh) return _current;
            _nextRefresh = now + Interval;
            try
            {
                schema.Reset();
                if (!await schema.HasTableAsync("social", "language_terms", ct) || !await schema.HasTableAsync("social", "link_rules", ct))
                {
                    return _current = LanguageSnapshot.Empty(now);   // migration 004 isn't live: nothing is blocked
                }
                var terms = await db.QueryAsync("SELECT id, term, list, replacement, category, language FROM social.language_terms", null,
                    r => new LanguageTerm(r.Get<long>("id"), r.Get<string>("term"), LanguageTerm.ParseList(r.Get<string>("list")),
                        r.Get<string?>("replacement"), r.Get<string?>("category"), r.Get<string?>("language")), ct);
                var rules = await db.QueryAsync("SELECT id, domain, rule, match, category FROM social.link_rules", null,
                    r => new LinkRule(r.Get<long>("id"), r.Get<string>("domain"), r.Get<string>("rule") == "allow", r.Get<string>("match") switch
                    {
                        "tld" => LinkMatch.Tld,
                        "ip" => LinkMatch.Ip,
                        _ => LinkMatch.Domain,
                    }, r.Get<string?>("category")), ct);
                var snapshot = new LanguageSnapshot(new WordFilter(terms), new LinkPolicy(rules), terms.Count, rules.Count, now);
                if (_current is null || _current.TermCount != snapshot.TermCount || _current.RuleCount != snapshot.RuleCount)
                {
                    logger.LogInformation("Language policy loaded: {Terms} terms, {Rules} link rules", snapshot.TermCount, snapshot.RuleCount);
                }
                return _current = snapshot;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (_current is not null)
                {
                    logger.LogWarning(ex, "Reloading the language policy failed; keeping the last good copy ({Terms} terms, {Rules} link rules)",
                        _current.TermCount, _current.RuleCount);
                    return _current;
                }
                logger.LogWarning(ex, "Loading the language policy failed; nothing is blocked until it loads");
                return LanguageSnapshot.Empty(now);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
