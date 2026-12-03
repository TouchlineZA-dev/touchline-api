using Touchline.Api.Social.Data;
using Touchline.Social.Core.Moderation;

namespace Touchline.Api.Social.Services;

/// <summary>One text field of a write. Optional fields may be empty (they're returned as "").</summary>
public sealed record TextField(string? Text, string Name, int MaxLength, bool SingleLine = false, bool Optional = false);

/// <summary>
/// Everything a fan types passes through here before it is signed or stored (docs/api/errors.md, "Language and links"):
/// <list type="number">
/// <item>Muted accounts can't write (403 muted); during a swearing cooldown nothing is posted (keep_it_clean_cooldown).</item>
/// <item>Each field is cleaned (TextRules) and length-checked (invalid_text).</item>
/// <item>The language and link policy, across all the request's fields, in this order: hate (reject, strike: a signed
/// 24-hour automatic mute), links (unknown sites refused; adult top-level domains or a hate or sex-category term in a link earn a
/// strike), swear (reject, no strike; 5 in an hour start a 15-minute cooldown), soften (the word is replaced).</item>
/// </list>
/// The returned text (softened) is what gets hashed, signed and stored, so the ledger holds the softened words. Refused
/// content never reaches the ledger or the content tables; only a language event (kind and term id, never text) is kept.
/// Nothing a fan sees, and nothing logged, contains the matched word, phrase, list name or link rule: logs hold term ids.
/// </summary>
public sealed class TextPolicy(Db db, LedgerWriter ledger, TermStore terms, SchemaInfo schema, TimeProvider time, ILogger<TextPolicy> logger)
{
    public const string InvalidText = "invalid_text";

    public static readonly TimeSpan MuteLength = TimeSpan.FromHours(24);
    public static readonly TimeSpan CooldownLength = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan SwearWindow = TimeSpan.FromHours(1);
    public const int SwearLimit = 5;

    /// <summary>The reason recorded on an automatic mute (signed, moderators can see it). Never names the term.</summary>
    public const string AutoMuteReason = "Automatic 24-hour mute: blocked content.";

    /// <summary>Checks and returns the fields' final text (same order), refusing muted accounts first.</summary>
    public Task<string[]> CheckAsync(int userId, CancellationToken ct, params TextField[] fields) => CheckAsync(userId, gate: true, ct, fields);

    /// <param name="gate">False for writes allowed while muted (a report's note, a moderator's reason): the language policy still applies.</param>
    public async Task<string[]> CheckAsync(int userId, bool gate, CancellationToken ct, params TextField[] fields)
    {
        if (gate)
        {
            await EnsureCanWriteAsync(userId, ct);
            await EnsureNoCooldownAsync(userId, ct);
        }

        var texts = new string[fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            var f = fields[i];
            texts[i] = f.SingleLine ? TextRules.CleanLine(f.Text) : TextRules.Clean(f.Text);
            if (f.Optional && texts[i].Length == 0) continue;
            if (TextRules.Check(texts[i], f.Name, f.MaxLength) is { } problem) throw ApiProblem.BadRequest(InvalidText, problem);
        }

        var snapshot = await terms.GetAsync(ct);
        if (snapshot.TermCount == 0 && snapshot.RuleCount == 0) return texts;   // nothing imported: nothing is blocked
        var links = texts.Select(t => snapshot.RuleCount > 0 ? snapshot.Links.Find(t) : []).ToArray();

        // 1. Hate (anywhere, links included): refuse with a strike.
        foreach (var text in texts)
        {
            if (snapshot.Words.Find(text, TermList.Hate) is [var hate, ..])
            {
                throw await StrikeAsync(userId, "hate", hate.Term.Id, ct);
            }
        }

        // 2. Links: adult top-level domains, or a hate or sex-category term inside a link, earn a strike; anything not allowed is refused.
        var refused = false;
        for (var i = 0; i < texts.Length; i++)
        {
            foreach (var link in links[i])
            {
                var inLink = snapshot.Words.Find(link.Text, t => t.List == TermList.Hate || t.IsSexual);
                var verdict = snapshot.Links.Evaluate(link);
                if (verdict == LinkVerdict.Strike || inLink.Count > 0)
                {
                    throw await StrikeAsync(userId, "link_block", inLink.Count > 0 ? inLink[0].Term.Id : null, ct);
                }
                refused |= verdict == LinkVerdict.NotAllowed;
            }
        }
        if (refused)
        {
            await RecordEventAsync(userId, "link_block", null, ct);
            throw ModerationMessages.LinkNotAllowedProblem();
        }

        // 3. Swearing (outside links): refuse, no strike; repeated swearing starts a cooldown.
        for (var i = 0; i < texts.Length; i++)
        {
            if (snapshot.Words.Find(texts[i], TermList.Swear, Spans(links[i])) is [var swear, ..])
            {
                throw await SwearAsync(userId, swear.Term.Id, ct);
            }
        }

        // 4. Soften (outside links): replace the word, then check the length again.
        for (var i = 0; i < texts.Length; i++)
        {
            var soften = snapshot.Words.Find(texts[i], TermList.Soften, Spans(links[i]));
            if (soften.Count == 0) continue;
            texts[i] = WordFilter.Soften(texts[i], soften);
            logger.LogInformation("Softened {Count} word(s) for user {UserId} (term ids {TermIds})", soften.Count, userId,
                string.Join(",", soften.Select(m => m.Term.Id).Distinct()));
            if (TextRules.Check(texts[i], fields[i].Name, fields[i].MaxLength) is { } problem) throw ApiProblem.BadRequest(InvalidText, problem);
        }
        return texts;
    }

    /// <summary>For writes without text (votes, reactions): 403 muted while an automatic mute is running.</summary>
    public async Task EnsureCanWriteAsync(int userId, CancellationToken ct)
    {
        if (await MutedUntilAsync(userId, ct) is { } until) throw ModerationMessages.MutedUntil(until);
    }

    /// <summary>When the user's current automatic mute ends, or null if they aren't muted.</summary>
    public async Task<DateTimeOffset?> MutedUntilAsync(int userId, CancellationToken ct)
    {
        var last = await db.SingleAsync("""
            SELECT max(created_at) AS at FROM social.mod_actions WHERE action = 'auto_mute' AND target_type = 'user' AND target_id = @userId
            """, new { userId = (long)userId }, r => r.Opt<DateTimeOffset>("at"), ct);
        return last is { } at && at + MuteLength > time.GetUtcNow() ? at + MuteLength : null;
    }

    private async Task EnsureNoCooldownAsync(int userId, CancellationToken ct)
    {
        if (!await schema.HasTableAsync("social", "language_events", ct)) return;
        var last = await db.SingleAsync(
            "SELECT max(created_at) AS at FROM social.language_events WHERE user_id = @userId AND kind = 'cooldown'", new { userId }, r => r.Opt<DateTimeOffset>("at"), ct);
        if (last is { } at && at + CooldownLength > time.GetUtcNow()) throw ModerationMessages.Cooldown(at + CooldownLength);
    }

    /// <summary>A strike: a signed automatic mute ("mod" chain) and its language event, in one transaction.</summary>
    private async Task<ModerationProblem> StrikeAsync(int userId, string kind, long? termId, CancellationToken ct)
    {
        var at = await ledger.InSignedTransactionAsync(async tx =>
        {
            var (_, written) = await ModActionWriter.WriteAsync(tx, ledger, time, null, "auto_mute", "user", userId, AutoMuteReason, ct);
            await tx.ExecuteAsync("INSERT INTO social.language_events (user_id, kind, term_id) VALUES (@userId, @kind, @termId)",
                new { userId, kind, termId }, ct);
            return written;
        }, ct);
        logger.LogWarning("Language policy strike ({Kind}) for user {UserId}, term id {TermId}: muted for 24 hours", kind, userId, termId);
        return ModerationMessages.Blocked(at + MuteLength);
    }

    /// <summary>A swearing refusal; the 5th within an hour starts a 15-minute cooldown.</summary>
    private async Task<ModerationProblem> SwearAsync(int userId, long termId, CancellationToken ct)
    {
        var cooldown = await db.InTransactionAsync(async tx =>
        {
            await tx.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtext('language:' || @userId::text))", new { userId }, ct);
            await tx.ExecuteAsync("INSERT INTO social.language_events (user_id, kind, term_id) VALUES (@userId, 'swear', @termId)", new { userId, termId }, ct);
            var recent = await tx.ScalarAsync<long>("""
                SELECT count(*) FROM social.language_events WHERE user_id = @userId AND kind = 'swear' AND created_at > now() - @window
                """, new { userId, window = SwearWindow }, ct);
            if (recent < SwearLimit) return (DateTimeOffset?)null;
            await tx.ExecuteAsync("INSERT INTO social.language_events (user_id, kind) VALUES (@userId, 'cooldown')", new { userId }, ct);
            return time.GetUtcNow() + CooldownLength;
        }, ct);
        logger.LogInformation("Language policy refused swearing for user {UserId}, term id {TermId}{Cooldown}", userId, termId,
            cooldown is null ? "" : "; 15-minute cooldown started");
        return cooldown is { } until ? ModerationMessages.Cooldown(until) : ModerationMessages.KeepClean();
    }

    private async Task RecordEventAsync(int userId, string kind, long? termId, CancellationToken ct)
    {
        await db.ExecuteAsync("INSERT INTO social.language_events (user_id, kind, term_id) VALUES (@userId, @kind, @termId)", new { userId, kind, termId }, ct);
        logger.LogInformation("Language policy refused a link for user {UserId}", userId);
    }

    private static List<(int Start, int Length)> Spans(IReadOnlyList<FoundLink> links) => links.Select(l => (l.Start, l.Length)).ToList();
}
