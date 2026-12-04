using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Npgsql;
using Touchline.Api.Social.Data;
using Touchline.Social.Core;
using Touchline.Social.Core.Football;
using Touchline.Social.Core.Insight;
using Touchline.Social.Core.Integrity;
using Touchline.Social.Core.Moderation;

namespace Touchline.Api.Social.Services.Insight;

/// <summary>A counted split: counts and whole percentages (percentages null below 10 counted picks).</summary>
public sealed record SplitView(int Home, int Draw, int Away, int CountedTotal, int? HomePct, int? DrawPct, int? AwayPct);

public sealed record FlowView(string From, string To, int Count);

/// <summary>A goal or red card in the first half: minute (+ added time), kind (goal, own_goal, penalty, red_card), team and player.</summary>
public sealed record KeyEventView(int? Minute, int? ExtraMinute, string Kind, int? TeamId, string? TeamName, string? PlayerName);

/// <summary>A switch post ("Switched Pirates → Chiefs: …") among the most upvoted reasons.</summary>
public sealed record SwitchReasonView(long PostId, string From, string To, string Body, int Upvotes, AuthorView? Author);

public sealed record MySwitchView(string From, string To, long PostId, DateTimeOffset At);

/// <summary>
/// The half-time picture (023). While the window is open the split is live; once it closes it comes from the signed
/// halftime_snapshot. After full time: how the fans who switched and the fans who stuck did.
/// </summary>
public sealed record HalftimeView(bool Open, DateTimeOffset OpenedAt, DateTimeOffset ClosesAt, short? HomeScore, short? AwayScore,
    SplitView Before, SplitView After, int Switched, int? SwitchedPct, IReadOnlyList<FlowView> Flows, IReadOnlyList<KeyEventView> KeyEvents,
    IReadOnlyList<SwitchReasonView> TopReasons, int? SwitchersRightPct, int? StickersRightPct, long? SnapshotId)
{
    /// <summary>The caller's switch, if they made one.</summary>
    public MySwitchView? MySwitch { get; init; }

    /// <summary>True when the caller can switch now: the window is open, they have a pre-match pick and haven't switched.</summary>
    public bool CanSwitch { get; init; }
}

/// <summary>PUT /fixtures/{id}/pick/halftime: the switch and the insight as the caller now sees it.</summary>
public sealed record SwitchResult(int FixtureId, string From, string To, long PostId, InsightView Insight);

/// <summary>The detail a halftime_snapshot signs (canonical JSON, written once).</summary>
public sealed record HalftimeDetail(OutcomeCounts Before, OutcomeCounts After, IReadOnlyList<FlowView> Flows, IReadOnlyList<KeyEventView> KeyEvents,
    IReadOnlyList<SwitchReasonView> TopReasons);

/// <summary>When the API first saw a fixture at half-time and at full time (023). Windows and award clocks run from these.</summary>
public sealed class MatchMoments(Db db)
{
    public const string Halftime = "halftime";
    public const string Fulltime = "fulltime";

    public sealed record Moments(DateTimeOffset? Halftime, DateTimeOffset? Fulltime);

    public async Task<Moments> GetAsync(int fixtureId, CancellationToken ct)
    {
        var rows = await db.QueryAsync("SELECT moment, created_at FROM social.match_moments WHERE fixture_id = @fixtureId", new { fixtureId },
            r => (Moment: r.Get<string>("moment"), At: r.Get<DateTimeOffset>("created_at")), ct);
        return new Moments(rows.FirstOrDefault(r => r.Moment == Halftime).At is var h && h != default ? h : null,
            rows.FirstOrDefault(r => r.Moment == Fulltime).At is var f && f != default ? f : null);
    }

    /// <summary>Records half-time or full time the first time it's seen (the database checks the fixture really is there).</summary>
    public async Task<Moments> ObserveAsync(int fixtureId, short? state, CancellationToken ct)
    {
        var moment = state == MatchStates.HalfTime ? Halftime : MatchStates.IsFinished(state) ? Fulltime : null;
        if (moment is not null)
        {
            try
            {
                await db.ExecuteAsync("""
                    INSERT INTO social.match_moments (fixture_id, moment, created_at) VALUES (@fixtureId, @moment, now())
                    ON CONFLICT (fixture_id, moment) DO NOTHING
                    """, new { fixtureId, moment }, ct);
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
            {
                // The state moved on between our read and the insert; nothing to record.
            }
        }
        return await GetAsync(fixtureId, ct);
    }
}

/// <summary>
/// The half-time switch (023): fans with a pre-match pick may switch once, to a different pick, with a reason, while the
/// fixture is at half-time (at most Social:HalftimeWindowMinutes). The switch is a signed pick_switch plus a signed
/// "switch" post in the match thread. When the window closes the picture is frozen into a signed halftime_snapshot.
/// </summary>
public sealed class HalftimeService(Db db, LedgerWriter ledger, SchemaInfo schema, TextPolicy text, PostService posts, ThreadService threads,
    FootballFacts football, PickCounter picks, MatchMoments moments, IMemoryCache cache, IOptions<SocialRules> rules, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private SocialRules Rules => rules.Value;

    public async Task<(string From, string To, long PostId)> SwitchAsync(int fixtureId, int me, string? pick, string? reason, CancellationToken ct)
    {
        if (!await schema.HalftimeAwardsAsync(ct)) throw SchemaNotReady();
        var choice = pick?.Trim().ToLowerInvariant();
        if (!Outcomes.IsValid(choice)) throw ApiProblem.BadRequest("invalid_request", "pick must be 'home', 'draw' or 'away'.");
        var fixture = await football.GetAsync(fixtureId, ct) ?? throw ApiProblem.NotFound("fixture_not_found", "There's no fixture with that id.");
        var seen = await moments.ObserveAsync(fixtureId, fixture.StateId, ct);
        if (!HalftimeRules.IsOpen(fixture.StateId, seen.Halftime, time.GetUtcNow(), Rules.HalftimeWindowMinutes)
            || await db.ScalarAsync<long?>("SELECT id FROM social.halftime_snapshots WHERE fixture_id = @fixtureId", new { fixtureId }, ct) is not null)
        {
            throw NotHalftime();
        }
        if (await db.ScalarAsync<long?>("SELECT id FROM social.pick_switches WHERE fixture_id = @fixtureId AND user_id = @me", new { fixtureId, me }, ct) is not null)
        {
            throw AlreadySwitched();
        }
        var from = await picks.MyPickAsync(fixtureId, me, ct) ?? throw ApiProblem.Conflict("no_prematch_pick", "Only fans who picked before kickoff can switch.");
        if (from == choice) throw ApiProblem.Conflict("same_pick", "That's already your pick. Choose a different one to switch.");

        // The reason is text: the language and link policy (and a mute) apply, like any post.
        var cleaned = (await text.CheckAsync(me, ct, new TextField(reason, "The reason", HalftimeRules.ReasonMaxLength)))[0];
        if (cleaned.Length < HalftimeRules.ReasonMinLength)
            throw ApiProblem.BadRequest("invalid_text", $"The reason needs at least {HalftimeRules.ReasonMinLength} characters.");

        var body = $"Switched {Name(fixture, from)} → {Name(fixture, choice!)}: {cleaned}";
        var existingThread = await db.SingleAsync("SELECT id, is_hidden FROM social.threads WHERE kind = 'match' AND fixture_id = @fixtureId", new { fixtureId },
            r => (Id: r.Get<long>("id"), Hidden: r.Get<bool>("is_hidden")), ct);
        if (existingThread.Hidden) throw PostService.ThreadHidden();
        long postId;
        try
        {
            postId = await ledger.InSignedTransactionAsync(async tx =>
            {
                var threadId = existingThread != default ? existingThread.Id : await threads.GetOrCreateSystemAsync(tx, ThreadService.Match, fixtureId, ct);
                var post = await posts.InsertAsync(tx, threadId, null, me, "switch", body, ct);
                var id = await tx.ScalarAsync<long>("SELECT nextval('social.pick_switches_id_seq')", null, ct);
                var at = Timestamps.Now(time);
                var entry = await ledger.AppendAsync(tx, Chains.Picks(fixtureId), RecordTypes.PickSwitch, id,
                    Records.PickSwitch(id, fixtureId, me, from, choice!, cleaned, post.Id, at), at, ct);
                await tx.ExecuteAsync("""
                    INSERT INTO social.pick_switches (id, fixture_id, user_id, from_pick, to_pick, reason, post_id, created_at, content_hash, signature, key_id, ledger_seq)
                    VALUES (@id, @fixtureId, @me, @from, @choice, @cleaned, @postId, @at, @hash, @signature, @keyId, @seq)
                    """, new { id, fixtureId, me, from, choice, cleaned, postId = post.Id, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
                return post.Id;
            }, ct);
        }
        catch (PostgresException ex) when (ex.ConstraintName == "uq_pick_switches_once")
        {
            throw AlreadySwitched();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            throw NotHalftime();
        }
        cache.Remove(InsightService.CacheKey(fixtureId));
        return (from, choice!, postId);
    }

    /// <summary>
    /// The shared half-time picture for the insight, or null when the match never reached half-time (as far as the API
    /// saw). Takes the snapshot if the window has closed and it hasn't been taken yet.
    /// </summary>
    public async Task<HalftimeView?> BuildAsync(FixtureFacts fixture, string? outcome, CancellationToken ct)
    {
        if (!await schema.HalftimeAwardsAsync(ct)) return null;
        var seen = await moments.ObserveAsync(fixture.Id, fixture.StateId, ct);
        if (seen.Halftime is not { } openedAt) return null;
        var now = time.GetUtcNow();
        var closesAt = HalftimeRules.ClosesAt(openedAt, Rules.HalftimeWindowMinutes);
        var snapshot = await LoadSnapshotAsync(fixture.Id, ct);
        if (snapshot is null && HalftimeRules.HasClosed(fixture.StateId, openedAt, now, Rules.HalftimeWindowMinutes))
        {
            snapshot = await EnsureSnapshotAsync(fixture, ct);
        }

        HalftimeDetail detail;
        short? homeScore, awayScore;
        if (snapshot is not null)
        {
            detail = snapshot.Detail;
            (homeScore, awayScore) = (snapshot.HomeScore, snapshot.AwayScore);
        }
        else
        {
            detail = await LiveDetailAsync(fixture, ct);
            (homeScore, awayScore) = (fixture.HomeScore, fixture.AwayScore);
        }
        var tally = HalftimeRules.Tally(detail.Before, detail.Flows.SelectMany(f => Enumerable.Repeat((f.From, f.To), f.Count)).ToList());
        var (switchersRight, stickersRight) = HalftimeRules.Accuracy(await CountedFansAsync(fixture.Id, ct), outcome);
        return new HalftimeView(snapshot is null && HalftimeRules.IsOpen(fixture.StateId, openedAt, now, Rules.HalftimeWindowMinutes), openedAt, closesAt,
            homeScore, awayScore, Split(detail.Before), Split(detail.After), tally.Switched, tally.SwitchedPct, detail.Flows, detail.KeyEvents, detail.TopReasons,
            switchersRight, stickersRight, snapshot?.Id);
    }

    public async Task<MySwitchView?> MySwitchAsync(int fixtureId, int userId, CancellationToken ct) =>
        await db.SingleAsync("SELECT from_pick, to_pick, post_id, created_at FROM social.pick_switches WHERE fixture_id = @fixtureId AND user_id = @userId",
            new { fixtureId, userId }, r => new MySwitchView(r.Get<string>("from_pick"), r.Get<string>("to_pick"), r.Get<long>("post_id"), r.Get<DateTimeOffset>("created_at")), ct);

    public sealed record SnapshotRow(long Id, short? HomeScore, short? AwayScore, HalftimeDetail Detail);

    public async Task<SnapshotRow?> LoadSnapshotAsync(int fixtureId, CancellationToken ct) =>
        await db.SingleAsync("SELECT id, home_score, away_score, detail FROM social.halftime_snapshots WHERE fixture_id = @fixtureId", new { fixtureId },
            r => new SnapshotRow(r.Get<long>("id"), r.Opt<short>("home_score"), r.Opt<short>("away_score"),
                JsonSerializer.Deserialize<HalftimeDetail>(r.Get<string>("detail"), Json)!), ct);

    /// <summary>Freezes the half-time picture once the window has closed (signed, once per fixture).</summary>
    public async Task<SnapshotRow> EnsureSnapshotAsync(FixtureFacts fixture, CancellationToken ct)
    {
        if (await LoadSnapshotAsync(fixture.Id, ct) is { } existing) return existing;
        var detail = await LiveDetailAsync(fixture, ct);
        var tally = HalftimeRules.Tally(detail.Before, detail.Flows.SelectMany(f => Enumerable.Repeat((f.From, f.To), f.Count)).ToList());
        var json = JsonSerializer.Serialize(detail, Json);
        // The score at half-time: the first-half goals if events exist, else the score as the fixture had it.
        try
        {
            await ledger.InSignedTransactionAsync(async tx =>
            {
                await LedgerWriter.LockChainAsync(tx, Chains.Picks(fixture.Id), ct);
                if (await tx.ScalarAsync<long?>("SELECT id FROM social.halftime_snapshots WHERE fixture_id = @id", new { id = fixture.Id }, ct) is not null) return 0L;
                var id = await tx.ScalarAsync<long>("SELECT nextval('social.halftime_snapshots_id_seq')", null, ct);
                var at = Timestamps.Now(time);
                var (home, away) = await HalftimeScoreAsync(fixture, ct);
                var entry = await ledger.AppendAsync(tx, Chains.Picks(fixture.Id), RecordTypes.HalftimeSnapshot, id,
                    Records.HalftimeSnapshot(id, fixture.Id, home, away, detail.Before.Total, tally.Switched, json, at), at, ct);
                await tx.ExecuteAsync("""
                    INSERT INTO social.halftime_snapshots (id, fixture_id, home_score, away_score, counted_total, switched, detail, taken_at, content_hash, signature, key_id, ledger_seq)
                    VALUES (@id, @fixtureId, @home, @away, @countedTotal, @switched, @json, @at, @hash, @signature, @keyId, @seq)
                    """, new
                {
                    id, fixtureId = fixture.Id, home, away, countedTotal = detail.Before.Total, switched = tally.Switched, json, at,
                    hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq,
                }, ct);
                return id;
            }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Another request or instance took it first.
        }
        cache.Remove(InsightService.CacheKey(fixture.Id));
        return await LoadSnapshotAsync(fixture.Id, ct) ?? throw new InvalidOperationException($"No half-time snapshot for fixture {fixture.Id}.");
    }

    /// <summary>One background pass: records half-time moments and takes the snapshots that are due.</summary>
    public async Task<int> PassAsync(int lookbackDays, CancellationToken ct)
    {
        if (!await schema.HalftimeAwardsAsync(ct)) return 0;
        var candidates = await db.QueryAsync("""
            SELECT f.id FROM football.fixtures f
            WHERE f.starting_at <= now() AND f.starting_at >= now() - make_interval(days => @lookbackDays)
              AND (f.state_id = 3 OR EXISTS (SELECT 1 FROM social.match_moments m WHERE m.fixture_id = f.id AND m.moment = 'halftime'))
              AND NOT EXISTS (SELECT 1 FROM social.halftime_snapshots s WHERE s.fixture_id = f.id)
            LIMIT 200
            """, new { lookbackDays }, r => r.Get<int>("id"), ct);
        var taken = 0;
        foreach (var id in candidates)
        {
            if (await football.GetAsync(id, ct) is not { } fixture) continue;
            var seen = await moments.ObserveAsync(id, fixture.StateId, ct);
            if (HalftimeRules.HasClosed(fixture.StateId, seen.Halftime, time.GetUtcNow(), Rules.HalftimeWindowMinutes))
            {
                await EnsureSnapshotAsync(fixture, ct);
                taken++;
            }
        }
        return taken;
    }

    // ---- Reads ---------------------------------------------------------------------------------------------------------

    private async Task<HalftimeDetail> LiveDetailAsync(FixtureFacts fixture, CancellationToken ct)
    {
        var counts = await picks.CountAsync(fixture.Id, ct);
        var before = new OutcomeCounts(counts.Home, counts.Draw, counts.Away);
        var switches = await db.QueryAsync($"""
            SELECT s.from_pick, s.to_pick FROM social.pick_switches s
            WHERE s.fixture_id = @fixtureId AND {CountedSwitch("s")}
            """, new { fixtureId = fixture.Id, minAge = Rules.PickMinAccountAgeHours }, r => (r.Get<string>("from_pick"), r.Get<string>("to_pick")), ct);
        var tally = HalftimeRules.Tally(before, switches);
        return new HalftimeDetail(before, tally.After, tally.Flows.Select(f => new FlowView(f.From, f.To, f.Count)).ToList(),
            await KeyEventsAsync(fixture.Id, ct), await TopReasonsAsync(fixture, ct));
    }

    /// <summary>A switch counts when the fan's pre-match pick counted (the account-age guard at the time of the pick).</summary>
    private static string CountedSwitch(string s) => $"""
        EXISTS (SELECT 1 FROM social.match_picks p JOIN app.users u ON u.id = p.user_id
                WHERE p.id = (SELECT max(p2.id) FROM social.match_picks p2 WHERE p2.fixture_id = {s}.fixture_id AND p2.user_id = {s}.user_id)
                  AND u.created_at <= p.created_at - make_interval(hours => @minAge))
        """;

    /// <summary>Goals and red cards in the first half (added time included), oldest first. Overturned or withdrawn events are left out.</summary>
    private async Task<IReadOnlyList<KeyEventView>> KeyEventsAsync(int fixtureId, CancellationToken ct) =>
        await db.QueryAsync("""
            SELECT e.minute, e.extra_minute, e.type_id, e.team_id, t.name AS team_name, e.player_name
            FROM football.match_events e LEFT JOIN football.teams t ON t.id = e.team_id
            WHERE e.fixture_id = @fixtureId AND e.type_id = ANY(@types) AND COALESCE(e.rescinded, false) = false AND e.withdrawn_at IS NULL
              AND (e.minute IS NULL OR e.minute <= 45)
            ORDER BY e.minute NULLS LAST, e.extra_minute NULLS FIRST, e.sort_order NULLS LAST, e.id
            """, new { fixtureId, types = KeyEventTypes }, r => new KeyEventView(r.Opt<short>("minute"), r.Opt<short>("extra_minute"),
                KindOf(r.Get<short>("type_id")), r.Opt<int>("team_id"), r.Get<string?>("team_name"), r.Get<string?>("player_name")), ct);

    private static readonly short[] KeyEventTypes = [EventTypes.Goal, EventTypes.OwnGoal, EventTypes.PenaltyScored, EventTypes.RedCard, EventTypes.SecondYellowRed];

    private static string KindOf(short type) => type switch
    {
        EventTypes.Goal => "goal",
        EventTypes.OwnGoal => "own_goal",
        EventTypes.PenaltyScored => "penalty",
        _ => "red_card",
    };

    /// <summary>The three most upvoted visible switch posts (ties: earliest first).</summary>
    private async Task<IReadOnlyList<SwitchReasonView>> TopReasonsAsync(FixtureFacts fixture, CancellationToken ct) =>
        await db.QueryAsync("""
            SELECT p.id, s.from_pick, s.to_pick, p.body, p.upvotes, p.author_id, u.username
            FROM social.pick_switches s JOIN social.posts p ON p.id = s.post_id JOIN social.threads t ON t.id = p.thread_id
            LEFT JOIN app.users u ON u.id = p.author_id
            WHERE s.fixture_id = @fixtureId AND NOT (p.is_hidden OR t.is_hidden)
              AND NOT EXISTS (SELECT 1 FROM social.author_removals ar WHERE ar.target_type = 'post' AND ar.target_id = p.id)
            ORDER BY p.upvotes DESC, p.id
            LIMIT 3
            """, new { fixtureId = fixture.Id }, r => new SwitchReasonView(r.Get<long>("id"), r.Get<string>("from_pick"), r.Get<string>("to_pick"),
                r.Get<string>("body"), r.Get<int>("upvotes"), new AuthorView(r.Get<int>("author_id"), r.Get<string?>("username") ?? "fan")), ct);

    /// <summary>Every counted pre-match picker, with their final pick (after any switch) and whether they switched.</summary>
    private async Task<IReadOnlyList<(string FinalPick, bool Switched)>> CountedFansAsync(int fixtureId, CancellationToken ct) =>
        await db.QueryAsync("""
            WITH latest AS (
                SELECT DISTINCT ON (p.user_id) p.user_id, p.pick, p.created_at
                FROM social.match_picks p WHERE p.fixture_id = @fixtureId
                ORDER BY p.user_id, p.id DESC
            )
            SELECT COALESCE(s.to_pick, l.pick) AS final_pick, (s.id IS NOT NULL) AS switched
            FROM latest l JOIN app.users u ON u.id = l.user_id
            LEFT JOIN social.pick_switches s ON s.fixture_id = @fixtureId AND s.user_id = l.user_id
            WHERE u.created_at <= l.created_at - make_interval(hours => @minAge)
            """, new { fixtureId, minAge = Rules.PickMinAccountAgeHours }, r => (r.Get<string>("final_pick"), r.Get<bool>("switched")), ct);

    /// <summary>The half-time score: first-half goals from the events when there are any, else the fixture's score now.</summary>
    private async Task<(short? Home, short? Away)> HalftimeScoreAsync(FixtureFacts fixture, CancellationToken ct)
    {
        var hasEvents = await db.ScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM football.match_events WHERE fixture_id = @id AND withdrawn_at IS NULL)",
            new { id = fixture.Id }, ct);
        if (!hasEvents || fixture.StateId == MatchStates.HalfTime) return (fixture.HomeScore, fixture.AwayScore);
        var goals = (await KeyEventsAsync(fixture.Id, ct)).Where(e => e.Kind != "red_card").ToList();
        // An own goal counts for the other side; the event's team is the team of the player who scored it.
        short For(int? teamId) => (short)goals.Count(g => g.Kind == "own_goal" ? g.TeamId != teamId : g.TeamId == teamId);
        return (For(fixture.HomeTeamId), For(fixture.AwayTeamId));
    }

    private static SplitView Split(OutcomeCounts c)
    {
        var show = c.Total >= PickRules.MinCountedPicks;
        var pct = PickRules.Percentages(c.Home, c.Draw, c.Away);
        return new SplitView(c.Home, c.Draw, c.Away, c.Total, show ? pct.Home : null, show ? pct.Draw : null, show ? pct.Away : null);
    }

    private static string Name(FixtureFacts f, string outcome) => outcome switch
    {
        Outcomes.Home => f.HomeName,
        Outcomes.Away => f.AwayName,
        _ => "Draw",
    };

    public static ApiProblem SchemaNotReady() =>
        ApiProblem.Unavailable("schema_not_ready", "This needs migration 023 (half-time switch and awards), which isn't live yet.");

    private static ApiProblem NotHalftime() => ApiProblem.Conflict("not_halftime", "You can switch only during half-time.");

    private static ApiProblem AlreadySwitched() => ApiProblem.Conflict("already_switched", "You've already switched your pick for this match.");
}
