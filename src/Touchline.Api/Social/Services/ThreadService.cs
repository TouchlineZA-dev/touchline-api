using System.Data.Common;
using Microsoft.Extensions.Options;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Users;
using Touchline.Social.Core;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>
/// Threads: open threads started by fans, and system threads (one per fixture, team and player) that the service
/// opens itself on first use. Every thread opening is signed into the "threads" chain.
/// </summary>
public sealed class ThreadService(Db db, LedgerWriter ledger, TextPolicy text, PostService posts, SchemaInfo schema, IOptions<SocialRules> rules,
    TimeProvider time)
{
    public const string Match = "match";
    public const string Team = "team";
    public const string Player = "player";
    public const string Open = "open";

    private static readonly HashSet<string> Kinds = [Match, Team, Player, Open];

    private async Task<string> SelectAsync(CancellationToken ct) => $"""
        SELECT t.id, t.kind, t.title, t.fixture_id, t.team_id, t.player_id, t.created_by, u.username AS creator_name, t.created_at,
               t.post_count, t.last_post_at, t.is_hidden, t.content_hash, t.key_id, t.ledger_seq,
               {IntegritySql.Verified(await schema.HardeningAsync(ct), RecordTypes.Thread, "t.id", "t.ledger_seq", "'threads'")} AS verified
        FROM social.threads t
        LEFT JOIN app.users u ON u.id = t.created_by
        """;

    /// <summary>A hidden thread withholds its title and creator from everyone but moderators.</summary>
    private static Func<DbDataReader, ThreadView> Mapper(Viewer viewer) => r =>
    {
        var hidden = r.Get<bool>("is_hidden");
        var withheld = hidden && !viewer.IsModerator;
        var creator = r.Opt<int>("created_by");
        return new ThreadView(r.Get<long>("id"), r.Get<string>("kind"), withheld ? null : r.Get<string>("title"),
            r.Opt<int>("fixture_id"), r.Opt<int>("team_id"), r.Opt<int>("player_id"),
            withheld || creator is null ? null : new AuthorView(creator.Value, r.Get<string>("creator_name")),
            r.Get<DateTimeOffset>("created_at"), r.Get<int>("post_count"), r.Opt<DateTimeOffset>("last_post_at"), hidden,
            IntegrityView.From(r.Get<byte[]>("content_hash"), r.Get<string>("key_id"), r.Get<long>("ledger_seq")))
        {
            Verified = r.Opt<bool>("verified"),
        };
    };

    public async Task<ThreadView> GetAsync(long id, Viewer viewer, CancellationToken ct) =>
        await db.SingleAsync($"{await SelectAsync(ct)} WHERE t.id = @id", new { id }, Mapper(viewer), ct)
        ?? throw ApiProblem.NotFound("thread_not_found", "There's no thread with that id.");

    /// <summary>
    /// Threads with the newest activity first. Hidden threads are left out of lists (GET /threads/{id} still returns
    /// their placeholder). teamId matches the team's own thread and the match threads of its fixtures.
    /// </summary>
    public async Task<Paged<ThreadView>> ListAsync(string? kind, int? teamId, int? playerId, int? page, int? pageSize, Viewer viewer, CancellationToken ct,
        string? q = null)
    {
        if (kind is not null && !Kinds.Contains(kind)) throw ApiProblem.BadRequest("invalid_request", "kind must be match, team, player or open.");
        // Search (022): thread titles, case-insensitive, at least 2 characters. % and _ are matched literally.
        var search = string.IsNullOrWhiteSpace(q) ? null : q.Trim();
        if (search is not null && search.Length < 2) throw ApiProblem.BadRequest("invalid_request", "Search needs at least 2 characters.");
        if (search is { Length: > 100 }) search = search[..100];
        var pattern = search is null ? null : "%" + search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var (p, size, offset, fetch) = Paging.Of(page, pageSize);
        var rows = await db.QueryAsync($"""
            {await SelectAsync(ct)}
            WHERE NOT t.is_hidden
              AND (@pattern::text IS NULL OR t.title ILIKE @pattern::text ESCAPE '\')
              AND (@kind::text IS NULL OR t.kind = @kind::text)
              AND (@playerId::integer IS NULL OR t.player_id = @playerId::integer)
              AND (@teamId::integer IS NULL OR t.team_id = @teamId::integer
                   OR (t.kind = 'match' AND EXISTS (SELECT 1 FROM football.fixtures f
                        WHERE f.id = t.fixture_id AND @teamId::integer IN (f.home_team_id, f.away_team_id))))
            ORDER BY COALESCE(t.last_post_at, t.created_at) DESC, t.id DESC
            LIMIT @fetch OFFSET @offset
            """, new { kind, teamId, playerId, fetch, offset, pattern }, Mapper(viewer), ct);
        return Paging.Make(rows, p, size);
    }

    /// <summary>
    /// The fixture's, team's or player's thread. A signed-in fan's visit opens it on first use; an anonymous visit only
    /// reads (review I5: anonymous requests don't write signed records), so a thread nobody has opened yet is 404
    /// thread_not_found for them. 404 fixture/team/player_not_found if the football row doesn't exist.
    /// </summary>
    public async Task<ThreadView> GetOrCreateSystemAsync(string kind, int refId, Viewer viewer, CancellationToken ct)
    {
        var existing = await FindSystemAsync(db, kind, refId, ct);
        if (existing is not null) return await GetAsync(existing.Value, viewer, ct);
        if (viewer.Id is null)
        {
            await db.InTransactionAsync(tx => TitleAsync(tx, kind, refId, ct), ct);   // 404 for a football row that doesn't exist
            throw ApiProblem.NotFound("thread_not_found", "No one has started this thread yet. It opens when a signed-in fan visits.");
        }
        var id = await ledger.InSignedTransactionAsync(tx => GetOrCreateSystemAsync(tx, kind, refId, ct), ct);
        return await GetAsync(id, viewer, ct);
    }

    /// <summary>
    /// Get-or-create inside the caller's transaction (Calls use this for the match thread). Every thread opening is
    /// written to the "threads" chain, so locking that chain first serialises creators: the second caller finds the
    /// first one's thread. ON CONFLICT DO NOTHING on the partial unique index is the database-level backstop.
    /// </summary>
    public async Task<long> GetOrCreateSystemAsync(DbSession tx, string kind, int refId, CancellationToken ct)
    {
        await LedgerWriter.LockChainAsync(tx, Chains.Threads, ct);
        if (await FindSystemAsync(tx, kind, refId, ct) is { } found) return found;

        var title = await TitleAsync(tx, kind, refId, ct);
        var id = await tx.ScalarAsync<long>("SELECT nextval('social.threads_id_seq')", null, ct);
        var at = Timestamps.Now(time);
        int? fixtureId = kind == Match ? refId : null, teamId = kind == Team ? refId : null, playerId = kind == Player ? refId : null;
        var entry = await ledger.AppendAsync(tx, Chains.Threads, RecordTypes.Thread, id,
            Records.Thread(id, kind, title, fixtureId, teamId, playerId, null, at), at, ct);
        var column = Column(kind);
        var inserted = await tx.ExecuteAsync($"""
            INSERT INTO social.threads (id, kind, title, fixture_id, team_id, player_id, created_by, created_at, content_hash, signature, key_id, ledger_seq)
            VALUES (@id, @kind, @title, @fixtureId, @teamId, @playerId, NULL, @at, @hash, @signature, @keyId, @seq)
            ON CONFLICT ({column}) WHERE kind = '{kind}' DO NOTHING
            """, new { id, kind, title, fixtureId, teamId, playerId, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
        if (inserted == 0)
        {
            // Unreachable while every creator takes the chain lock; if it happens, roll back (the ledger entry with it).
            throw ApiProblem.Conflict("thread_race", "The thread was created at the same moment. Retry the request.");
        }
        return id;
    }

    /// <summary>An open thread with its first post, both signed, in one transaction.</summary>
    public async Task<(ThreadView Thread, PostView FirstPost)> CreateOpenAsync(int authorId, string? title, string? body, CancellationToken ct)
    {
        // Title and body are checked together, so the language policy's order (hate, links, swear, soften) holds across both.
        var checkedText = await text.CheckAsync(authorId, ct,
            new TextField(title, "The title", rules.Value.ThreadTitleMaxLength, SingleLine: true), new TextField(body, "The post", rules.Value.PostMaxLength));
        var (cleanTitle, cleanBody) = (checkedText[0], checkedText[1]);
        var (threadId, postId) = await ledger.InSignedTransactionAsync(async tx =>
        {
            var id = await tx.ScalarAsync<long>("SELECT nextval('social.threads_id_seq')", null, ct);
            var at = Timestamps.Now(time);
            var entry = await ledger.AppendAsync(tx, Chains.Threads, RecordTypes.Thread, id,
                Records.Thread(id, Open, cleanTitle, null, null, null, authorId, at), at, ct);
            await tx.ExecuteAsync("""
                INSERT INTO social.threads (id, kind, title, created_by, created_at, content_hash, signature, key_id, ledger_seq)
                VALUES (@id, 'open', @cleanTitle, @authorId, @at, @hash, @signature, @keyId, @seq)
                """, new { id, cleanTitle, authorId, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
            var post = await posts.InsertAsync(tx, id, null, authorId, "take", cleanBody, ct);
            return (id, post.Id);
        }, ct);
        return (await GetAsync(threadId, Viewer.Of(authorId), ct), await posts.GetAsync(postId, Viewer.Of(authorId), ct));
    }

    private static Task<long?> FindSystemAsync(Db db, string kind, int refId, CancellationToken ct) =>
        db.ScalarAsync<long?>($"SELECT id FROM social.threads WHERE kind = @kind AND {Column(kind)} = @refId", new { kind, refId }, ct);

    private static Task<long?> FindSystemAsync(DbSession tx, string kind, int refId, CancellationToken ct) =>
        tx.ScalarAsync<long?>($"SELECT id FROM social.threads WHERE kind = @kind AND {Column(kind)} = @refId", new { kind, refId }, ct);

    private static string Column(string kind) => kind switch
    {
        Match => "fixture_id",
        Team => "team_id",
        Player => "player_id",
        _ => throw new ArgumentException($"'{kind}' isn't a system thread kind.", nameof(kind)),
    };

    /// <summary>"Home v Away", the team's name, or the player's name, from the football schema (cut to the title limit).</summary>
    private async Task<string> TitleAsync(DbSession tx, string kind, int refId, CancellationToken ct)
    {
        var title = kind switch
        {
            Match => await tx.ScalarAsync<string>("""
                SELECT COALESCE(h.name, 'Home') || ' v ' || COALESCE(a.name, 'Away') FROM football.fixtures f
                LEFT JOIN football.teams h ON h.id = f.home_team_id LEFT JOIN football.teams a ON a.id = f.away_team_id
                WHERE f.id = @refId
                """, new { refId }, ct) ?? throw ApiProblem.NotFound("fixture_not_found", "There's no fixture with that id."),
            Team => await tx.ScalarAsync<string>("SELECT name FROM football.teams WHERE id = @refId", new { refId }, ct)
                ?? throw ApiProblem.NotFound("team_not_found", "There's no team with that id."),
            Player => await tx.ScalarAsync<string>("""
                SELECT COALESCE(NULLIF(display_name, ''), NULLIF(common_name, ''), NULLIF(trim(concat_ws(' ', firstname, lastname)), ''), 'Player ' || id)
                FROM football.players WHERE id = @refId
                """, new { refId }, ct) ?? throw ApiProblem.NotFound("player_not_found", "There's no player with that id."),
            _ => throw new ArgumentException(kind, nameof(kind)),
        };
        return Touchline.Social.Core.Moderation.TextRules.Truncate(Touchline.Social.Core.Moderation.TextRules.CleanLine(title), rules.Value.ThreadTitleMaxLength);
    }
}
