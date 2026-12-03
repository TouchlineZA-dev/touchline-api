using System.Data.Common;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Npgsql;
using Touchline.Api.Social.Data;
using Touchline.Social.Core;
using Touchline.Social.Core.Integrity;
using Touchline.Social.Core.Moderation;

namespace Touchline.Api.Social.Services;

public sealed record ModActionView(long Id, AuthorView? Moderator, string Action, string TargetType, long TargetId, string Reason, DateTimeOffset CreatedAt, IntegrityView Integrity);

public sealed record ModResult(string TargetType, long TargetId, bool IsHidden, ModActionView Action);

/// <summary>A report as moderators see it. Reporter is null unless reveal=true was asked for (and logged).</summary>
public sealed record ReportView(long Id, string TargetType, long TargetId, string Reason, string? Note, string Status, DateTimeOffset CreatedAt,
    int ReportsOnTarget, bool TargetHidden, AuthorView? Reporter, DateTimeOffset? ResolvedAt, int? ResolvedBy);

public sealed record ReportReceipt(long Id, string TargetType, long TargetId, string Reason, string Status, DateTimeOffset CreatedAt);

/// <summary>
/// Moderation and reports. Moderators hide; nobody edits other people's words. Every action is a signed
/// social.mod_actions row in the "mod" chain, written in the same transaction as the flag change. Reports keep who
/// filed them and their note encrypted (AES-256-GCM, FieldEncryptor); a keyed lookup stops duplicate reports.
/// </summary>
public sealed class ModerationService(Db db, LedgerWriter ledger, IntegrityKeys keys, LiveBroadcaster broadcast, TextPolicy text, IOptions<SocialRules> rules,
    TimeProvider time, ILogger<ModerationService> logger)
{
    public static readonly IReadOnlySet<string> TargetTypes = new HashSet<string> { "thread", "post", "room_message", "room" };
    public static readonly IReadOnlySet<string> ReportReasons = new HashSet<string> { "abuse", "hate", "spam", "misinformation", "personal_info", "other" };

    public const string ReporterContext = "report:reporter";
    public const string NoteContext = "report:note";

    private static string Table(string targetType) => targetType switch
    {
        "thread" => "social.threads",
        "post" => "social.posts",
        "room_message" => "social.room_messages",
        "room" => "social.rooms",
        _ => throw ApiProblem.BadRequest("invalid_target", "targetType must be thread, post, room_message or room."),
    };

    /// <summary>A moderator's reason: required, one line, and through the language policy like anything else people type (no mute gate).</summary>
    private async Task<string> ReasonAsync(int moderatorId, string? reason, CancellationToken ct)
    {
        if (TextRules.CleanLine(reason) is not { Length: > 0 } r || r.Length > rules.Value.ModReasonMaxLength)
            throw ApiProblem.BadRequest("invalid_text", $"A reason is required (at most {rules.Value.ModReasonMaxLength} characters).");
        return (await text.CheckAsync(moderatorId, gate: false, ct, new TextField(r, "The reason", rules.Value.ModReasonMaxLength, SingleLine: true)))[0];
    }

    /// <summary>Hide (hide = true) or unhide a thread, post, room message or room, with a signed mod action.</summary>
    public async Task<ModResult> SetHiddenAsync(int moderatorId, string targetType, long targetId, bool hide, string? reason, CancellationToken ct)
    {
        Table(targetType);
        var cleanReason = await ReasonAsync(moderatorId, reason, ct);
        var change = await ledger.InSignedTransactionAsync(async tx =>
        {
            var hidden = await LockTargetAsync(tx, targetType, targetId, ct);
            if (hidden == hide) throw ApiProblem.Conflict("no_change", hide ? $"That {targetType} is already hidden." : $"That {targetType} isn't hidden.");
            return await ApplyHiddenAsync(tx, moderatorId, hide ? "hide" : "unhide", targetType, targetId, hide, cleanReason, ct);
        }, ct);
        await AnnounceAsync(change, hide, targetType, targetId, ct);
        return new ModResult(targetType, targetId, hide, (await ActionAsync(change.ActionId, ct))!);
    }

    private sealed record HiddenChange(long ActionId, long? RoomId);

    /// <summary>Locks the "mod" chain and the target row; returns whether it's hidden (404 if it doesn't exist).</summary>
    private static async Task<bool> LockTargetAsync(DbSession tx, string targetType, long targetId, CancellationToken ct)
    {
        await LedgerWriter.LockChainAsync(tx, Chains.Moderation, ct);
        return await tx.ScalarAsync<bool?>($"SELECT is_hidden FROM {Table(targetType)} WHERE id = @targetId FOR UPDATE", new { targetId }, ct)
            ?? throw ApiProblem.NotFound("target_not_found", $"There's no {targetType} with that id.");
    }

    /// <summary>Writes the signed action and changes the flag, in the caller's transaction.</summary>
    private async Task<HiddenChange> ApplyHiddenAsync(DbSession tx, int? moderatorId, string action, string targetType, long targetId, bool hide,
        string reason, CancellationToken ct)
    {
        var id = await WriteActionAsync(tx, moderatorId, action, targetType, targetId, reason, ct);
        await tx.ExecuteAsync(hide
            ? $"UPDATE {Table(targetType)} SET is_hidden = true, hidden_at = now(), hidden_by = @moderatorId, hidden_reason = @reason WHERE id = @targetId"
            : $"UPDATE {Table(targetType)} SET is_hidden = false, hidden_at = NULL, hidden_by = NULL, hidden_reason = NULL WHERE id = @targetId",
            new { targetId, moderatorId, reason }, ct);
        long? room = targetType == "room_message"
            ? await tx.ScalarAsync<long>("SELECT room_id FROM social.room_messages WHERE id = @targetId", new { targetId }, ct)
            : null;
        return new HiddenChange(id, room);
    }

    /// <summary>
    /// After the commit (so a refresh agrees with the event): a hidden message disappears live; a hidden room tells
    /// everyone in it and empties its group (review M1).
    /// </summary>
    private async Task AnnounceAsync(HiddenChange change, bool hide, string targetType, long targetId, CancellationToken ct)
    {
        if (!hide) return;
        if (change.RoomId is { } r) await broadcast.MessageHiddenAsync(new MessageHiddenEvent(r, targetId), ct);
        if (targetType == "room") await broadcast.RoomHiddenAsync(new RoomHiddenEvent(targetId), ct);
    }

    /// <summary>
    /// The integrity verifier hides a record that failed verification, as a signed "integrity_hide" action with no
    /// moderator (review M5). Returns the action id, or null when the target was already hidden.
    /// </summary>
    public async Task<long?> SystemHideAsync(string targetType, long targetId, string problem, CancellationToken ct)
    {
        var reason = Touchline.Social.Core.Moderation.TextRules.Truncate("Integrity check failed: " + problem, rules.Value.ModReasonMaxLength);
        var change = await ledger.InSignedTransactionAsync(async tx =>
        {
            if (await LockTargetAsync(tx, targetType, targetId, ct)) return null;
            return await ApplyHiddenAsync(tx, null, "integrity_hide", targetType, targetId, true, reason, ct);
        }, ct);
        if (change is null) return null;
        await AnnounceAsync(change, true, targetType, targetId, ct);
        return change.ActionId;
    }

    /// <summary>Inserts a signed mod action in the caller's transaction ("mod" chain).</summary>
    private async Task<long> WriteActionAsync(DbSession tx, int? moderatorId, string action, string targetType, long targetId, string reason, CancellationToken ct) =>
        (await ModActionWriter.WriteAsync(tx, ledger, time, moderatorId, action, targetType, targetId, reason, ct)).Id;

    private const string ActionSelect = """
        SELECT a.id, a.moderator_id, u.username, a.action, a.target_type, a.target_id, a.reason, a.created_at, a.content_hash, a.key_id, a.ledger_seq
        FROM social.mod_actions a LEFT JOIN app.users u ON u.id = a.moderator_id
        """;

    private static ModActionView MapAction(DbDataReader r) => new(r.Get<long>("id"),
        r.Opt<int>("moderator_id") is { } m ? new AuthorView(m, r.Get<string>("username")) : null,
        r.Get<string>("action"), r.Get<string>("target_type"), r.Get<long>("target_id"), r.Get<string>("reason"), r.Get<DateTimeOffset>("created_at"),
        IntegrityView.From(r.Get<byte[]>("content_hash"), r.Get<string>("key_id"), r.Get<long>("ledger_seq")));

    private Task<ModActionView?> ActionAsync(long id, CancellationToken ct) => db.SingleAsync($"{ActionSelect} WHERE a.id = @id", new { id }, MapAction, ct);

    /// <summary>The moderation log, newest first.</summary>
    public async Task<Paged<ModActionView>> ActionsAsync(int? page, int? pageSize, CancellationToken ct)
    {
        var (p, size, offset, fetch) = Paging.Of(page, pageSize);
        var rows = await db.QueryAsync($"{ActionSelect} ORDER BY a.id DESC LIMIT @fetch OFFSET @offset", new { fetch, offset }, MapAction, ct);
        return Paging.Make(rows, p, size);
    }

    /// <summary>
    /// A report. The reporter's id and the note are encrypted; reporter_lookup (an HMAC of target and user) lets the
    /// database refuse a second report of the same item by the same person without storing who they are.
    /// </summary>
    public async Task<ReportReceipt> ReportAsync(int reporterId, string? targetType, long targetId, string? reason, string? note, CancellationToken ct)
    {
        var type = targetType?.Trim().ToLowerInvariant() ?? "";
        var table = Table(type);
        var cleanReason = reason?.Trim().ToLowerInvariant() ?? "";
        if (!ReportReasons.Contains(cleanReason))
            throw ApiProblem.BadRequest("invalid_request", $"reason must be one of: {string.Join(", ", ReportReasons.Order())}.");
        // A muted fan (or one in a swearing cooldown) can still report: someone who was muted may be the one being abused
        // (team decision, 2026-12). The note still goes through the language policy, and the reports rate limit applies.
        var checkedNote = (await text.CheckAsync(reporterId, gate: false, ct, new TextField(note, "The note", rules.Value.ReportNoteMaxLength, Optional: true)))[0];
        var cleanNote = checkedNote.Length == 0 ? null : checkedNote;
        if (await db.ScalarAsync<long?>($"SELECT id FROM {table} WHERE id = @targetId", new { targetId }, ct) is null)
            throw ApiProblem.NotFound("target_not_found", $"There's no {type} with that id.");

        var lookup = keys.Encryption.Lookup("report", $"{type}:{targetId}:{reporterId}");
        var reporterEnc = keys.Encryption.Encrypt(reporterId.ToString(System.Globalization.CultureInfo.InvariantCulture), ReporterContext);
        var noteEnc = cleanNote is null ? null : keys.Encryption.Encrypt(cleanNote, NoteContext);
        try
        {
            return (await db.SingleAsync("""
                INSERT INTO social.reports (target_type, target_id, reason, reporter_lookup, reporter_enc, note_enc)
                VALUES (@type, @targetId, @cleanReason, @lookup, @reporterEnc, @noteEnc)
                RETURNING id, target_type, target_id, reason, status, created_at
                """, new { type, targetId, cleanReason, lookup, reporterEnc, noteEnc }, r => new ReportReceipt(r.Get<long>("id"), r.Get<string>("target_type"),
                    r.Get<long>("target_id"), r.Get<string>("reason"), r.Get<string>("status"), r.Get<DateTimeOffset>("created_at")), ct))!;
        }
        catch (PostgresException ex) when (ex.ConstraintName == "uq_reports_once")
        {
            throw ApiProblem.Conflict("already_reported", "You've already reported this.");
        }
    }

    /// <summary>
    /// The moderation queue. The note is decrypted for moderators; the reporter stays hidden unless reveal is true,
    /// and each reveal is first written as a signed "reveal_reporter" mod action (needs migration 002; without it,
    /// 503 schema_not_ready and nothing is revealed).
    /// </summary>
    public Task<Paged<ReportView>> QueueAsync(int moderatorId, string? status, bool reveal, int? page, int? pageSize, CancellationToken ct) =>
        QueueAsync(moderatorId, status, reveal, page, pageSize, null, ct);

    private async Task<Paged<ReportView>> QueueAsync(int moderatorId, string? status, bool reveal, int? page, int? pageSize, long? onlyId, CancellationToken ct)
    {
        var s = (status ?? "open").ToLowerInvariant();
        if (s is not ("open" or "actioned" or "dismissed" or "all")) throw ApiProblem.BadRequest("invalid_request", "status must be open, actioned, dismissed or all.");
        var (p, size, offset, fetch) = Paging.Of(page, pageSize);
        var rows = await db.QueryAsync("""
            SELECT * FROM (
            SELECT r.id, r.target_type, r.target_id, r.reason, r.note_enc, r.reporter_enc, r.status, r.created_at, r.resolved_at, r.resolved_by,
                   count(*) OVER (PARTITION BY r.target_type, r.target_id)::int AS on_target,
                   CASE r.target_type
                       WHEN 'thread' THEN (SELECT is_hidden FROM social.threads WHERE id = r.target_id)
                       WHEN 'post' THEN (SELECT is_hidden FROM social.posts WHERE id = r.target_id)
                       WHEN 'room_message' THEN (SELECT is_hidden FROM social.room_messages WHERE id = r.target_id)
                       WHEN 'room' THEN (SELECT is_hidden FROM social.rooms WHERE id = r.target_id)
                   END AS target_hidden
            FROM social.reports r
            WHERE (@s = 'all' OR r.status = @s)
            ) q
            WHERE (@onlyId::bigint IS NULL OR q.id = @onlyId::bigint)
            ORDER BY q.created_at, q.id
            LIMIT @fetch OFFSET @offset
            """, new { s, onlyId, fetch, offset }, r => (Id: r.Get<long>("id"), Type: r.Get<string>("target_type"), Target: r.Get<long>("target_id"),
                Reason: r.Get<string>("reason"), NoteEnc: r.Get<byte[]?>("note_enc"), ReporterEnc: r.Get<byte[]>("reporter_enc"), Status: r.Get<string>("status"),
                CreatedAt: r.Get<DateTimeOffset>("created_at"), ResolvedAt: r.Opt<DateTimeOffset>("resolved_at"), ResolvedBy: r.Opt<int>("resolved_by"),
                OnTarget: r.Get<int>("on_target"), Hidden: r.Opt<bool>("target_hidden") ?? false), ct);

        var views = new List<ReportView>();
        foreach (var row in rows.Take(size))
        {
            AuthorView? reporter = null;
            if (reveal)
            {
                await LogRevealAsync(moderatorId, row.Id, ct);
                // A reporter that won't decrypt stays unknown (null), never "user 0" (review I6).
                if (int.TryParse(Decrypt(row.ReporterEnc, ReporterContext, row.Id), System.Globalization.CultureInfo.InvariantCulture, out var reporterId))
                {
                    var name = await db.ScalarAsync<string>("SELECT username FROM app.users WHERE id = @reporterId", new { reporterId }, ct);
                    reporter = new AuthorView(reporterId, name ?? "");
                }
            }
            views.Add(new ReportView(row.Id, row.Type, row.Target, row.Reason, row.NoteEnc is null ? null : Decrypt(row.NoteEnc, NoteContext, row.Id),
                row.Status, row.CreatedAt, row.OnTarget, row.Hidden, reporter, row.ResolvedAt, row.ResolvedBy));
        }
        return new Paged<ReportView>(views, p, size, rows.Count > size);
    }

    private async Task LogRevealAsync(int moderatorId, long reportId, CancellationToken ct)
    {
        try
        {
            await ledger.InSignedTransactionAsync(tx => WriteActionAsync(tx, moderatorId, "reveal_reporter", "report", reportId, "Reporter revealed to a moderator", ct), ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation && ex.ConstraintName == "mod_actions_action_check")
        {
            throw ApiProblem.Unavailable("schema_not_ready", "Revealing a reporter needs migration 002 (so the reveal can be logged). The reporter stays hidden.");
        }
    }

    /// <summary>Decrypts a report field. A value that won't decrypt is logged (without its content) and shown as null.</summary>
    private string? Decrypt(byte[] value, string context, long reportId)
    {
        try
        {
            return keys.Encryption.Decrypt(value, context);
        }
        catch (CryptographicException)
        {
            logger.LogError("Report {ReportId}: the {Context} field couldn't be decrypted (wrong key, or the value was changed)", reportId, context);
            return null;
        }
    }

    /// <summary>
    /// Resolve a report, atomically (review L5): one signed transaction locks the report row, checks it's still open,
    /// writes exactly one mod action and updates the report(s). hide: a signed hide of the target, or, if the target is
    /// already hidden, a signed action_report on the report; every open report on that target is marked actioned.
    /// dismiss: a signed dismiss_report and this report marked dismissed. A second moderator gets 409 report_resolved.
    /// </summary>
    public async Task<ReportView> ResolveAsync(int moderatorId, long reportId, string? action, string? reason, CancellationToken ct)
    {
        var verb = action?.Trim().ToLowerInvariant();
        if (verb is not ("hide" or "dismiss")) throw ApiProblem.BadRequest("invalid_request", "action must be 'hide' or 'dismiss'.");
        var cleanReason = await ReasonAsync(moderatorId, reason, ct);
        HiddenChange? change = null;
        (string Type, long Target) target = default;
        try
        {
            await ledger.InSignedTransactionAsync(async tx =>
            {
                change = null;
                await LedgerWriter.LockChainAsync(tx, Chains.Moderation, ct);
                var row = await tx.SingleAsync("SELECT target_type, target_id, status FROM social.reports WHERE id = @reportId FOR UPDATE", new { reportId },
                    r => (Type: r.Get<string>("target_type"), Target: r.Get<long>("target_id"), Status: r.Get<string>("status")), ct);
                if (row == default) throw ApiProblem.NotFound("report_not_found", "There's no report with that id.");
                if (row.Status != "open") throw ApiProblem.Conflict("report_resolved", "This report has already been resolved.");
                target = (row.Type, row.Target);
                if (verb == "dismiss")
                {
                    await WriteActionAsync(tx, moderatorId, "dismiss_report", "report", reportId, cleanReason, ct);
                    await tx.ExecuteAsync("UPDATE social.reports SET status = 'dismissed', resolved_at = now(), resolved_by = @moderatorId WHERE id = @reportId",
                        new { moderatorId, reportId }, ct);
                    return true;
                }
                if (await LockTargetAsync(tx, row.Type, row.Target, ct))
                {
                    await WriteActionAsync(tx, moderatorId, "action_report", "report", reportId, cleanReason, ct);
                }
                else
                {
                    change = await ApplyHiddenAsync(tx, moderatorId, "hide", row.Type, row.Target, true, cleanReason, ct);
                }
                await tx.ExecuteAsync("""
                    UPDATE social.reports SET status = 'actioned', resolved_at = now(), resolved_by = @moderatorId
                    WHERE target_type = @type AND target_id = @target AND status = 'open'
                    """, new { moderatorId, type = row.Type, target = row.Target }, ct);
                return true;
            }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation && ex.ConstraintName == "mod_actions_action_check")
        {
            throw ApiProblem.Unavailable("schema_not_ready", "Closing a report on an item that's already hidden needs migration 003 (action_report).");
        }
        if (change is not null) await AnnounceAsync(change, true, target.Type!, target.Target, ct);
        return (await QueueAsync(moderatorId, "all", false, 1, 1, reportId, ct)).Items.Single();
    }
}
