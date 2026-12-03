using Microsoft.Extensions.Options;
using Npgsql;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Users;
using Touchline.Social.Core;
using Touchline.Social.Core.Calls;
using Touchline.Social.Core.Football;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services;

/// <summary>
/// Calls: predictions checked automatically against the final score. Only before kickoff (the API checks, and the
/// database trigger enforces it), one per person per fixture per template, never edited or deleted. Each Call is
/// a post (kind "call") in the match thread; the post and the Call are both signed into chain thread:{id}.
/// Votes (agree/disagree) are one per person, before lock, never changed, never on your own Call, and signed too.
/// "Before kickoff" means before the EARLIER of the Call's stored lock and the fixture's current kickoff, while the
/// fixture is still in a not-started state (review M2): a kickoff brought forward by the sync locks Calls and votes.
/// </summary>
public sealed class CallService(Db db, LedgerWriter ledger, ThreadService threads, PostService posts, CallReader reader, TextPolicy text,
    IOptions<SocialRules> rules, TimeProvider time)
{
    public const int ReasoningMaxLength = 1000;

    public static readonly IReadOnlySet<string> Statuses = new HashSet<string> { "open", "won", "lost", "void" };

    public async Task<CallView> GetAsync(long id, Viewer viewer, CancellationToken ct) =>
        await reader.GetAsync(id, viewer, ct) ?? throw ApiProblem.NotFound("call_not_found", "There's no Call with that id.");

    public async Task<CallView> CreateAsync(int me, int fixtureId, string? template, IReadOnlyDictionary<string, string>? parameters, int confidence,
        string? reasoning, CancellationToken ct)
    {
        var (normalized, errors) = CallTemplates.Validate(template, parameters);
        if (confidence < rules.Value.MinConfidence || confidence > rules.Value.MaxConfidence)
        {
            errors = [.. errors, $"'confidence' must be between {rules.Value.MinConfidence} and {rules.Value.MaxConfidence}."];
        }
        if (normalized is null || errors.Count > 0) throw ApiProblem.BadRequest("invalid_call", "Fix the problems listed in 'errors'.", errors);
        var templateId = template!.Trim().ToLowerInvariant();
        // Checked even without reasoning, so a muted fan can't make a Call.
        var checkedReasoning = (await text.CheckAsync(me, ct, new TextField(reasoning, "The reasoning", ReasoningMaxLength, Optional: true)))[0];
        var cleanReasoning = checkedReasoning.Length == 0 ? null : checkedReasoning;

        var fixture = await db.SingleAsync("""
            SELECT f.starting_at, f.state_id, COALESCE(h.name, 'Home') AS home, COALESCE(a.name, 'Away') AS away
            FROM football.fixtures f LEFT JOIN football.teams h ON h.id = f.home_team_id LEFT JOIN football.teams a ON a.id = f.away_team_id
            WHERE f.id = @fixtureId
            """, new { fixtureId }, r => (Kickoff: r.Opt<DateTimeOffset>("starting_at"), State: r.Opt<short>("state_id"),
                Home: r.Get<string>("home"), Away: r.Get<string>("away")), ct);
        if (fixture == default) throw ApiProblem.NotFound("fixture_not_found", "There's no fixture with that id.");
        if (fixture.Kickoff is not { } kickoff) throw ApiProblem.Conflict("no_kickoff_time", "This fixture has no kickoff time yet, so it can't take Calls.");
        if (time.GetUtcNow() >= kickoff || !MatchStates.IsNotStarted(fixture.State)) throw CallLocked();
        if (await db.ScalarAsync<long?>("SELECT id FROM social.calls WHERE author_id = @me AND fixture_id = @fixtureId AND template = @templateId",
                new { me, fixtureId, templateId }, ct) is not null)
        {
            throw CallExists();
        }

        var body = cleanReasoning ?? CallTemplates.Describe(templateId, normalized, fixture.Home, fixture.Away);
        var existingThread = await db.SingleAsync("SELECT id, is_hidden FROM social.threads WHERE kind = 'match' AND fixture_id = @fixtureId", new { fixtureId },
            r => (Id: r.Get<long>("id"), Hidden: r.Get<bool>("is_hidden")), ct);
        if (existingThread.Hidden) throw PostService.ThreadHidden();
        try
        {
            var callId = await ledger.InSignedTransactionAsync(async tx =>
            {
                var threadId = existingThread != default ? existingThread.Id : await threads.GetOrCreateSystemAsync(tx, ThreadService.Match, fixtureId, ct);
                var post = await posts.InsertAsync(tx, threadId, null, me, "call", body, ct);
                var id = await tx.ScalarAsync<long>("SELECT nextval('social.calls_id_seq')", null, ct);
                var at = Timestamps.Now(time);
                var entry = await ledger.AppendAsync(tx, Chains.Thread(threadId), RecordTypes.Call, id,
                    Records.Call(id, post.Id, me, fixtureId, templateId, normalized, confidence, kickoff, at), at, ct);
                await tx.ExecuteAsync("""
                    INSERT INTO social.calls (id, post_id, author_id, fixture_id, template, params, confidence, locks_at, created_at,
                                              content_hash, signature, key_id, ledger_seq)
                    VALUES (@id, @postId, @me, @fixtureId, @templateId, @params::jsonb, @confidence, @kickoff, @at, @hash, @signature, @keyId, @seq)
                    """, new
                    {
                        id, postId = post.Id, me, fixtureId, templateId, @params = CallReader.SerializeParams(normalized), confidence = (short)confidence,
                        kickoff, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq,
                    }, ct);
                return id;
            }, ct);
            return await GetAsync(callId, Viewer.Of(me), ct);
        }
        catch (PostgresException ex) when (ex.ConstraintName == "uq_calls_author_fixture_template")
        {
            throw CallExists();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation && IsLockRefusal(ex))
        {
            // The database refused it: kickoff passed between the API's check and the insert (or the clocks differ).
            throw CallLocked();
        }
    }

    /// <summary>Agree or disagree, once, before the effective lock, not on your own Call. Signed into the thread's chain.</summary>
    public async Task<CallView> VoteAsync(long callId, int me, string? side, CancellationToken ct)
    {
        await text.EnsureCanWriteAsync(me, ct);
        var normalizedSide = side?.Trim().ToLowerInvariant();
        if (normalizedSide is not ("agree" or "disagree")) throw ApiProblem.BadRequest("invalid_request", "side must be 'agree' or 'disagree'.");
        var call = await db.SingleAsync("""
            SELECT c.author_id, c.locks_at, c.status, p.thread_id, p.is_hidden, t.is_hidden AS thread_hidden, f.starting_at, f.state_id
            FROM social.calls c JOIN social.posts p ON p.id = c.post_id JOIN social.threads t ON t.id = p.thread_id
            LEFT JOIN football.fixtures f ON f.id = c.fixture_id
            WHERE c.id = @callId
            """, new { callId }, r => (AuthorId: r.Get<int>("author_id"), LocksAt: r.Get<DateTimeOffset>("locks_at"), Status: r.Get<string>("status"),
                ThreadId: r.Get<long>("thread_id"), Hidden: r.Get<bool>("is_hidden"), ThreadHidden: r.Get<bool>("thread_hidden"),
                Kickoff: r.Opt<DateTimeOffset>("starting_at"), State: r.Opt<short>("state_id")), ct);
        if (call == default) throw ApiProblem.NotFound("call_not_found", "There's no Call with that id.");
        if (call.AuthorId == me) throw ApiProblem.BadRequest("own_call", "You can't vote on your own Call.");
        if (call.Status != "open" || time.GetUtcNow() >= EffectiveLock(call.LocksAt, call.Kickoff) || !MatchStates.IsNotStarted(call.State)) throw CallLocked();
        if (call.ThreadHidden) throw PostService.ThreadHidden();
        if (call.Hidden) throw ApiProblem.Conflict("post_hidden", "This Call has been hidden by a moderator.");
        if (await db.ScalarAsync<long?>("SELECT id FROM social.call_votes WHERE call_id = @callId AND user_id = @me", new { callId, me }, ct) is not null)
            throw AlreadyVoted();

        try
        {
            await ledger.InSignedTransactionAsync(async tx =>
            {
                var id = await tx.ScalarAsync<long>("SELECT nextval('social.call_votes_id_seq')", null, ct);
                var at = Timestamps.Now(time);
                var entry = await ledger.AppendAsync(tx, Chains.Thread(call.ThreadId), RecordTypes.CallVote, id,
                    Records.CallVote(id, callId, me, normalizedSide, at), at, ct);
                await tx.ExecuteAsync("""
                    INSERT INTO social.call_votes (id, call_id, user_id, side, created_at, content_hash, signature, key_id, ledger_seq)
                    VALUES (@id, @callId, @me, @normalizedSide, @at, @hash, @signature, @keyId, @seq)
                    """, new { id, callId, me, normalizedSide, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
                return id;
            }, ct);
        }
        catch (PostgresException ex) when (ex.ConstraintName == "uq_call_votes")
        {
            throw AlreadyVoted();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation && ex.MessageText.Contains("own Call", StringComparison.Ordinal))
        {
            throw ApiProblem.BadRequest("own_call", "You can't vote on your own Call.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation && IsLockRefusal(ex))
        {
            throw CallLocked();
        }
        return await GetAsync(callId, Viewer.Of(me), ct);
    }

    /// <summary>The moment a Call stops taking votes: its stored lock, or the fixture's current kickoff if that's earlier.</summary>
    public static DateTimeOffset EffectiveLock(DateTimeOffset locksAt, DateTimeOffset? currentKickoff) =>
        currentKickoff is { } k && k < locksAt ? k : locksAt;

    /// <summary>A fixture's Calls. sort: new (default) or contrarian (most disagreed-with first).</summary>
    public async Task<Paged<CallView>> ForFixtureAsync(int fixtureId, string? sort, int? page, int? pageSize, Viewer viewer, CancellationToken ct)
    {
        var order = sort?.ToLowerInvariant() switch
        {
            null or "" or "new" => "c.created_at DESC, c.id DESC",
            "contrarian" => "(disagree - agree) DESC, disagree DESC, c.created_at DESC, c.id DESC",
            _ => throw ApiProblem.BadRequest("invalid_request", "sort must be 'new' or 'contrarian'."),
        };
        var (p, size, offset, fetch) = Paging.Of(page, pageSize);
        var rows = await db.QueryAsync($"SELECT * FROM ({await reader.SelectAsync(ct)} WHERE c.fixture_id = @fixtureId) c ORDER BY {order} LIMIT @fetch OFFSET @offset",
            new { fixtureId, me = viewer.Id, fetch, offset }, CallReader.Mapper(viewer), ct);
        return Paging.Make(rows, p, size);
    }

    /// <summary>A fan's Calls, newest first; status filters to open, won, lost or void (as shown: signed resolutions only).</summary>
    public async Task<Paged<CallView>> ForUserAsync(int userId, string? status, int? page, int? pageSize, Viewer viewer, CancellationToken ct)
    {
        if (status is not null && !Statuses.Contains(status)) throw ApiProblem.BadRequest("invalid_request", "status must be open, won, lost or void.");
        var (p, size, offset, fetch) = Paging.Of(page, pageSize);
        var rows = await db.QueryAsync($"""
            SELECT * FROM ({await reader.SelectAsync(ct)} WHERE c.author_id = @userId AND NOT (p.is_hidden OR t.is_hidden)) c
            WHERE (@status::text IS NULL OR c.status = @status::text)
            ORDER BY c.created_at DESC, c.id DESC LIMIT @fetch OFFSET @offset
            """, new { userId, status, me = viewer.Id, fetch, offset }, CallReader.Mapper(viewer), ct);
        return Paging.Make(rows, p, size);
    }

    private static bool IsLockRefusal(PostgresException ex) =>
        ex.MessageText.Contains("kicked off", StringComparison.Ordinal) || ex.MessageText.Contains("is locked", StringComparison.Ordinal);

    private static ApiProblem CallLocked() => ApiProblem.Conflict("call_locked", "This match has kicked off: Calls and votes are locked.");

    private static ApiProblem CallExists() => ApiProblem.Conflict("call_exists", "You've already made this kind of Call on this match.");

    private static ApiProblem AlreadyVoted() => ApiProblem.Conflict("already_voted", "You've already voted on this Call. Votes can't be changed.");
}
