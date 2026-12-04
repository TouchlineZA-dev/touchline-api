using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Npgsql;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Users;
using Touchline.Social.Core;
using Touchline.Social.Core.Insight;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services.Insight;

/// <summary>
/// Match Insight (022): fans' win picks, top predictors, head to head, form, buzz and a simple stats estimate.
/// It's fan opinion and plain football facts, nothing more. Picks can be changed until kickoff (the latest
/// counts); at kickoff the picks and every prediction source are frozen into a signed pick_snapshot, and from then on the
/// insight is served from that snapshot only.
/// </summary>
public sealed class InsightService(Db db, LedgerWriter ledger, SchemaInfo schema, FootballFacts football, PickCounter picks, CallerTally callers,
    IEnumerable<IPredictionSource> sources, HalftimeService halftime, IMemoryCache cache, IOptions<SocialRules> rules, TimeProvider time, ILogger<InsightService> logger)
{
    private SocialRules Rules => rules.Value;

    public static string CacheKey(int fixtureId) => $"social:insight:{fixtureId}";

    /// <summary>Picks are allowed while muted: they carry no text. 10 a minute (rate limit), changeable until kickoff.</summary>
    public async Task<PickResult> PickAsync(int fixtureId, int me, string? pick, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw PostService.SchemaNotReady();
        var choice = pick?.Trim().ToLowerInvariant();
        if (!Outcomes.IsValid(choice)) throw ApiProblem.BadRequest("invalid_request", "pick must be 'home', 'draw' or 'away'.");
        var fixture = await football.GetAsync(fixtureId, ct) ?? throw FixtureNotFound();
        if (fixture.Kickoff is null) throw ApiProblem.Conflict("no_kickoff_time", "This match has no kickoff time yet, so it can't take picks.");
        if (fixture.LockedAt(time.GetUtcNow())) throw PickLocked();
        try
        {
            await ledger.InSignedTransactionAsync(async tx =>
            {
                var id = await tx.ScalarAsync<long>("SELECT nextval('social.match_picks_id_seq')", null, ct);
                var at = Timestamps.Now(time);
                var entry = await ledger.AppendAsync(tx, Chains.Picks(fixtureId), RecordTypes.MatchPick, id, Records.MatchPick(id, fixtureId, me, choice!, at), at, ct);
                await tx.ExecuteAsync("""
                    INSERT INTO social.match_picks (id, fixture_id, user_id, pick, created_at, content_hash, signature, key_id, ledger_seq)
                    VALUES (@id, @fixtureId, @me, @choice, @at, @hash, @signature, @keyId, @seq)
                    """, new { id, fixtureId, me, choice, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
                return id;
            }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            // The database's own kickoff check (check_pick_insert) refused it: kickoff came first.
            throw PickLocked();
        }
        cache.Remove(CacheKey(fixtureId));
        return new PickResult(fixtureId, choice!, await GetAsync(fixtureId, Viewer.Of(me), ct));
    }

    public async Task<InsightView> GetAsync(int fixtureId, Viewer viewer, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw PostService.SchemaNotReady();
        var shared = await cache.GetOrCreateAsync(CacheKey(fixtureId), async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(Math.Max(1, Rules.InsightCacheSeconds));
            return await BuildSharedAsync(fixtureId, ct);
        }) ?? throw FixtureNotFound();
        if (!shared.Locked && shared.Fixture.LockedAt(time.GetUtcNow()))
        {
            // Cached before kickoff and kickoff has passed since: rebuild so only the snapshot is served from now on.
            cache.Remove(CacheKey(fixtureId));
            shared = await BuildSharedAsync(fixtureId, ct) ?? throw FixtureNotFound();
            cache.Set(CacheKey(fixtureId), shared, TimeSpan.FromSeconds(Math.Max(1, Rules.InsightCacheSeconds)));
        }
        var myPick = viewer.Id is { } id ? await picks.MyPickAsync(fixtureId, id, ct) : null;
        var view = Shape(shared, myPick);
        if (shared.Halftime is { } ht && viewer.Id is { } me)
        {
            var mine = await halftime.MySwitchAsync(fixtureId, me, ct);
            view = view with { Halftime = ht with { MySwitch = mine, CanSwitch = ht.Open && myPick is not null && mine is null } };
        }
        return view;
    }

    /// <summary>Everything that's the same for every caller, cached for a few seconds.</summary>
    private sealed record Shared(FixtureFacts Fixture, bool Locked, PickCounts Counts, CallersSummary Callers, HeadToHeadView HeadToHead, FormView Form,
        BuzzView Buzz, SharesView? Estimate, ResultView? Result, bool FromSnapshot, DateTimeOffset? SnapshotAt, long? SnapshotId, HalftimeView? Halftime);

    private async Task<Shared?> BuildSharedAsync(int fixtureId, CancellationToken ct)
    {
        var fixture = await football.GetAsync(fixtureId, ct);
        if (fixture is null) return null;
        var now = time.GetUtcNow();
        var locked = fixture.LockedAt(now);

        var meetings = await football.HeadToHeadAsync(fixture.HomeTeamId, fixture.AwayTeamId, fixture.Kickoff, ct);
        var (h, d, a) = FootballFacts.Summary(meetings, fixture.HomeTeamId);
        var headToHead = new HeadToHeadView(
            meetings.Select(m => new MeetingView(m.FixtureId, m.Kickoff, m.HomeName, m.AwayName, m.HomeScore, m.AwayScore,
                MatchOutcome.ResultFor(m.Outcome, m.HomeTeamId == fixture.HomeTeamId)!)).ToList(), h, d, a);
        var form = new FormView(await football.FormAsync(fixture.HomeTeamId, fixture.Kickoff, ct), await football.FormAsync(fixture.AwayTeamId, fixture.Kickoff, ct));
        var buzz = await BuzzAsync(fixtureId, ct);

        PickCounts counts;
        CallersSummary callerSummary;
        SharesView? estimate;
        PickSnapshotRow? snapshot = null;
        if (locked && fixture.Kickoff is not null)
        {
            // After kickoff only the frozen snapshot is served (taken now if the background pass hasn't got to it yet).
            snapshot = await EnsureSnapshotAsync(fixture, ct);
            counts = new PickCounts(snapshot.Total, snapshot.CountedTotal, snapshot.Home, snapshot.Draw, snapshot.Away);
            var callCount = (await callers.TallyAsync(fixtureId, ct)).CallCount;
            callerSummary = Summarise(snapshot.Sources.GetValueOrDefault(TopPredictorsSource.SourceName), callCount);
            estimate = snapshot.Sources.GetValueOrDefault(StatsSource.SourceName) is { } s ? View(s) : null;
        }
        else
        {
            counts = await picks.CountAsync(fixtureId, ct);
            var tally = await callers.TallyAsync(fixtureId, ct);
            callerSummary = Summarise(Shares.FromWeights(tally.Home, tally.Draw, tally.Away), tally.CallCount);
            var stats = await new StatsSource(football).SharesAsync(fixture, ct);
            estimate = stats is null ? null : View(stats);
        }

        ResultView? result = null;
        var finalOutcome = MatchOutcome.Of(fixture.Result, now, Rules);
        var halftimeView = locked ? await halftime.BuildAsync(fixture, finalOutcome, ct) : null;
        if (finalOutcome is { } outcome)
        {
            int? calledIt = null;
            if (outcome != MatchOutcome.Void && counts.CountedTotal >= PickRules.MinCountedPicks)
            {
                var right = outcome switch { Outcomes.Home => counts.Home, Outcomes.Draw => counts.Draw, _ => counts.Away };
                calledIt = (int)Math.Round(right * 100m / counts.CountedTotal, MidpointRounding.AwayFromZero);
            }
            result = new ResultView(fixture.HomeScore, fixture.AwayScore, outcome, calledIt);
        }
        return new Shared(fixture, locked, counts, callerSummary, headToHead, form, buzz, estimate, result, snapshot is not null, snapshot?.TakenAt, snapshot?.Id,
            halftimeView);
    }

    private static InsightView Shape(Shared s, string? myPick)
    {
        var show = PickRules.ShowSplit(s.Counts.CountedTotal, s.Locked, myPick is not null);
        var pct = PickRules.Percentages(s.Counts.Home, s.Counts.Draw, s.Counts.Away);
        var picks = new PickSummary(s.Counts.Total, s.Counts.CountedTotal,
            show ? s.Counts.Home : null, show ? s.Counts.Draw : null, show ? s.Counts.Away : null,
            show ? pct.Home : null, show ? pct.Draw : null, show ? pct.Away : null,
            myPick, s.Locked, s.Counts.CountedTotal < PickRules.MinCountedPicks);
        var f = s.Fixture;
        return new InsightView(f.Id, f.HomeName, f.AwayName, f.HomeTeamId, f.AwayTeamId, f.CompetitionName, f.Kickoff, f.StateId, picks, s.Callers,
            s.HeadToHead, s.Form, s.Buzz, s.Estimate, s.Result, s.FromSnapshot, s.SnapshotAt, s.SnapshotId) { Halftime = s.Halftime };
    }

    private static CallersSummary Summarise(Shares? shares, int callCount)
    {
        if (shares is null || callCount == 0) return new CallersSummary(callCount, null, null, null, null);
        var v = View(shares);
        return new CallersSummary(callCount, v.HomePct, v.DrawPct, v.AwayPct, shares.Leans);
    }

    private static SharesView View(Shares s)
    {
        var p = PickRules.Percentages((int)Math.Round(s.Home * 10000), (int)Math.Round(s.Draw * 10000), (int)Math.Round(s.Away * 10000));
        return new SharesView(p.Home, p.Draw, p.Away);
    }

    private async Task<BuzzView> BuzzAsync(int fixtureId, CancellationToken ct) =>
        (await db.SingleAsync("""
            WITH thread AS (SELECT id FROM social.threads WHERE kind = 'match' AND fixture_id = @fixtureId AND NOT is_hidden),
            posts AS (SELECT p.author_id FROM social.posts p WHERE p.thread_id IN (SELECT id FROM thread) AND NOT p.is_hidden),
            calls AS (SELECT c.author_id FROM social.calls c JOIN social.posts p ON p.id = c.post_id WHERE c.fixture_id = @fixtureId AND NOT p.is_hidden),
            pickers AS (SELECT DISTINCT user_id AS author_id FROM social.match_picks WHERE fixture_id = @fixtureId)
            SELECT (SELECT count(*) FROM posts)::int AS posts, (SELECT count(*) FROM calls)::int AS calls,
                   (SELECT count(DISTINCT author_id) FROM (SELECT author_id FROM posts UNION SELECT author_id FROM calls UNION SELECT author_id FROM pickers) x)::int AS fans
            """, new { fixtureId }, r => new BuzzView(r.Get<int>("posts"), r.Get<int>("calls"), r.Get<int>("fans")), ct))!;

    // ---- Kickoff snapshot ---------------------------------------------------------------------------------------------

    public sealed record PickSnapshotRow(long Id, int FixtureId, int Home, int Draw, int Away, int Total, int CountedTotal,
        IReadOnlyDictionary<string, Shares> Sources, DateTimeOffset TakenAt);

    /// <summary>The fixture's snapshot, taking it now (signed, once) if it doesn't exist yet. Only after kickoff.</summary>
    public async Task<PickSnapshotRow> EnsureSnapshotAsync(FixtureFacts fixture, CancellationToken ct)
    {
        if (await LoadSnapshotAsync(fixture.Id, ct) is { } existing) return existing;
        if (!fixture.LockedAt(time.GetUtcNow())) throw new InvalidOperationException("A pick snapshot is taken only after kickoff.");
        var counts = await picks.CountAsync(fixture.Id, ct);
        var shares = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            try
            {
                if (await source.SharesAsync(fixture, ct) is { } s) shares[source.Name] = s.Format();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One broken source never blocks the snapshot; it's just missing from it.
                logger.LogError(ex, "Prediction source {Source} failed for fixture {FixtureId}", source.Name, fixture.Id);
            }
        }
        try
        {
            await ledger.InSignedTransactionAsync(async tx =>
            {
                await LedgerWriter.LockChainAsync(tx, Chains.Picks(fixture.Id), ct);
                if (await tx.ScalarAsync<long?>("SELECT id FROM social.pick_snapshots WHERE fixture_id = @id", new { id = fixture.Id }, ct) is not null) return 0L;
                var id = await tx.ScalarAsync<long>("SELECT nextval('social.pick_snapshots_id_seq')", null, ct);
                var at = Timestamps.Now(time);
                var record = Records.PickSnapshot(id, fixture.Id, counts.Home, counts.Draw, counts.Away, counts.Total, counts.CountedTotal, shares, at);
                var entry = await ledger.AppendAsync(tx, Chains.Picks(fixture.Id), RecordTypes.PickSnapshot, id, record, at, ct);
                await tx.ExecuteAsync("""
                    INSERT INTO social.pick_snapshots (id, fixture_id, home, draw, away, total, counted_total, sources, taken_at, content_hash, signature, key_id, ledger_seq)
                    VALUES (@id, @fixtureId, @home, @draw, @away, @total, @countedTotal, CAST(@sources AS jsonb), @at, @hash, @signature, @keyId, @seq)
                    """, new
                {
                    id, fixtureId = fixture.Id, home = counts.Home, draw = counts.Draw, away = counts.Away, total = counts.Total, countedTotal = counts.CountedTotal,
                    sources = JsonSerializer.Serialize(shares), at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq,
                }, ct);
                return id;
            }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Another instance or request took it first.
        }
        cache.Remove(CacheKey(fixture.Id));
        return await LoadSnapshotAsync(fixture.Id, ct) ?? throw new InvalidOperationException($"No pick snapshot for fixture {fixture.Id}.");
    }

    public async Task<PickSnapshotRow?> LoadSnapshotAsync(int fixtureId, CancellationToken ct) =>
        await db.SingleAsync("""
            SELECT id, fixture_id, home, draw, away, total, counted_total, sources::text AS sources, taken_at FROM social.pick_snapshots WHERE fixture_id = @fixtureId
            """, new { fixtureId }, r => new PickSnapshotRow(r.Get<long>("id"), r.Get<int>("fixture_id"), r.Get<int>("home"), r.Get<int>("draw"), r.Get<int>("away"),
                r.Get<int>("total"), r.Get<int>("counted_total"),
                CallReader.ParseParams(r.Get<string>("sources")).ToDictionary(kv => kv.Key, kv => Shares.Parse(kv.Value)), r.Get<DateTimeOffset>("taken_at")), ct);

    /// <summary>One background pass: snapshots for fixtures that kicked off recently and don't have one yet.</summary>
    public async Task<int> SnapshotPassAsync(int lookbackDays, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) return 0;
        var due = await db.QueryAsync("""
            SELECT f.id FROM football.fixtures f
            WHERE f.starting_at <= now() AND f.starting_at >= now() - make_interval(days => @lookbackDays)
              AND NOT EXISTS (SELECT 1 FROM social.pick_snapshots s WHERE s.fixture_id = f.id)
            ORDER BY f.starting_at
            LIMIT 200
            """, new { lookbackDays }, r => r.Get<int>("id"), ct);
        var taken = 0;
        foreach (var id in due)
        {
            if (await football.GetAsync(id, ct) is not { } fixture || !fixture.LockedAt(time.GetUtcNow())) continue;
            await EnsureSnapshotAsync(fixture, ct);
            taken++;
        }
        return taken;
    }

    // ---- Track record --------------------------------------------------------------------------------------------------

    /// <summary>
    /// How each prediction source did over decided matches that have a snapshot: matches, hit rate (the side it leaned to
    /// happened), the 3-outcome Brier score and calibration. Void matches are left out.
    /// </summary>
    public async Task<TrackRecordView> TrackRecordAsync(int? seasonId, int? competitionId, CancellationToken ct)
    {
        if (!await schema.FanZoneAsync(ct)) throw PostService.SchemaNotReady();
        var halftimeLive = await schema.HalftimeAwardsAsync(ct);
        var rows = await db.QueryAsync($"""
            SELECT s.sources::text AS sources, f.state_id, f.home_score, f.away_score, f.starting_at,
                   {(halftimeLive ? "(SELECT h.detail FROM social.halftime_snapshots h WHERE h.fixture_id = s.fixture_id)" : "NULL::text")} AS halftime
            FROM social.pick_snapshots s JOIN football.fixtures f ON f.id = s.fixture_id
            WHERE (@seasonId::integer IS NULL OR f.season_id = @seasonId::integer)
              AND (@competitionId::integer IS NULL OR f.competition_id = @competitionId::integer)
            """, new { seasonId, competitionId }, r => (Sources: WithHalftime(CallReader.ParseParams(r.Get<string>("sources")), r.Get<string?>("halftime")),
                Result: new Touchline.Social.Core.Calls.FixtureResult(r.Opt<short>("state_id"), r.Opt<short>("home_score"), r.Opt<short>("away_score"), r.Opt<DateTimeOffset>("starting_at"))), ct);
        var now = time.GetUtcNow();
        var decided = rows.Select(r => (r.Sources, Outcome: MatchOutcome.Of(r.Result, now, Rules)))
            .Where(r => r.Outcome is not null and not MatchOutcome.Void).ToList();
        var results = new List<SourceTrackRecord>();
        foreach (var source in sources.Select(s => (Name: s.Name, Label: s.Label)).Append((Name: HalftimeFansSource, Label: HalftimeFansLabel)))
        {
            var scored = decided.Where(r => r.Sources.ContainsKey(source.Name))
                .Select(r => new ScoredPrediction(Shares.Parse(r.Sources[source.Name]), r.Outcome!)).ToList();
            var record = Accuracy.Score(scored);
            results.Add(new SourceTrackRecord(source.Name, source.Label, record.Matches, record.HitRate, record.Brier,
                record.Calibration.Select(b => new CalibrationBucketView(b.From, b.To, b.Count, b.MeanPredicted, b.ObservedRate)).ToList()));
        }
        return new TrackRecordView(seasonId, competitionId, decided.Count, results);
    }

    /// <summary>The fans' split after the half-time switch, scored like a source (from the signed half-time snapshot, 10+ counted picks).</summary>
    public const string HalftimeFansSource = "halftimeFans";
    public const string HalftimeFansLabel = "Fans at half-time";

    private static IReadOnlyDictionary<string, string> WithHalftime(IReadOnlyDictionary<string, string> sources, string? halftimeDetail)
    {
        if (halftimeDetail is null) return sources;
        var after = JsonSerializer.Deserialize<HalftimeDetail>(halftimeDetail, new JsonSerializerOptions(JsonSerializerDefaults.Web))?.After;
        if (after is null || after.Total < PickRules.MinCountedPicks) return sources;
        var merged = new Dictionary<string, string>(sources, StringComparer.Ordinal) { [HalftimeFansSource] = Shares.FromWeights(after.Home, after.Draw, after.Away)!.Format() };
        return merged;
    }

    private static ApiProblem FixtureNotFound() => ApiProblem.NotFound("fixture_not_found", "There's no fixture with that id.");

    private static ApiProblem PickLocked() => ApiProblem.Conflict("pick_locked", "Picks lock at kickoff.");
}
