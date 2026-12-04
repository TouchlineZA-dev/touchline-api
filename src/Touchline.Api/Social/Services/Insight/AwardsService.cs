using System.Text.Json;
using Microsoft.Extensions.Options;
using Npgsql;
using Touchline.Api.Business;
using Touchline.Api.Social.Data;
using Touchline.Api.Social.Users;
using Touchline.Social.Core;
using Touchline.Social.Core.Football;
using Touchline.Social.Core.Insight;
using Touchline.Social.Core.Integrity;

namespace Touchline.Api.Social.Services.Insight;

/// <summary>
/// A player up for an award. playerId is the Sportmonks player id (what lineups and match events carry). The stat line
/// comes from match events (assists only where goal events name one). votes/pct only when results are showing.
/// </summary>
public sealed record AwardCandidateView(long PlayerId, string Name, string? ImageUrl, int? TeamId, string? TeamName, short? Jersey, bool Starter,
    int Goals, int Assists, int YellowCards, int RedCards, int? Votes, int? Pct)
{
    /// <summary>For Man of the Weekend: the match this player won Man of the Match in.</summary>
    public int? FixtureId { get; init; }
}

public sealed record AwardTeamView(int? TeamId, string? TeamName, IReadOnlyList<AwardCandidateView> Players);

/// <summary>A winner or top-3 place in a closed vote.</summary>
public sealed record AwardPlaceView(long PlayerId, string Name, int? TeamId, string? TeamName, int Votes, int Pct)
{
    public int? FixtureId { get; init; }
}

public sealed record AwardResultView(IReadOnlyList<AwardPlaceView> Winners, IReadOnlyList<AwardPlaceView> Top3, DateTimeOffset ClosedAt, long ResultId);

/// <summary>
/// GET /fixtures/{id}/motm. available is false when the match has no lineups. Percentages and counts show after you vote
/// or once voting closes; then result has the winner(s) (a tie is shared) and the top 3.
/// </summary>
public sealed record MotmView(int FixtureId, bool Available, bool Open, DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, long? MyVote,
    int TotalVotes, int CountedTotal, bool ShowResults, IReadOnlyList<AwardTeamView> Teams, AwardResultView? Result, string Info);

/// <summary>GET /gameweeks/{id}/motw: the round's Man of the Match winners as candidates.</summary>
public sealed record MotwView(int GameweekId, string? GameweekName, int? Number, bool Available, bool Open, DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt,
    long? MyVote, int TotalVotes, int CountedTotal, bool ShowResults, IReadOnlyList<AwardCandidateView> Candidates, AwardResultView? Result);

public sealed record HallOfFameEntry(string Award, long PlayerId, string Name, int? TeamId, string? TeamName, int? FixtureId, int? GameweekId,
    string? Label, DateTimeOffset ClosedAt, bool Shared);

public sealed record HallOfFamePlayer(long PlayerId, string Name, string? TeamName, int Motm, int Motw);

/// <summary>GET /awards: every Man of the Match and Man of the Weekend winner, newest first, and the count per player.</summary>
public sealed record HallOfFameView(int? SeasonId, IReadOnlyList<HallOfFameEntry> Winners, IReadOnlyList<HallOfFamePlayer> Players);

/// <summary>The detail a motm_result / motw_result signs.</summary>
public sealed record AwardDetail(IReadOnlyList<AwardPlaceView> Winners, IReadOnlyList<AwardPlaceView> Top3);

/// <summary>
/// Touchline Man of the Match and Man of the Weekend (023). Fans vote (the latest vote counts, signed), the account-age
/// guard decides which votes count, and the result is frozen into a signed record when voting closes.
/// </summary>
public sealed class AwardsService(Db db, LedgerWriter ledger, SchemaInfo schema, FootballFacts football, MatchMoments moments,
    IOptions<SocialRules> rules, TimeProvider time)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private SocialRules Rules => rules.Value;

    // ---- Man of the Match ----------------------------------------------------------------------------------------------

    public async Task<MotmView> MotmAsync(int fixtureId, Viewer viewer, CancellationToken ct)
    {
        await RequireSchemaAsync(ct);
        var fixture = await football.GetAsync(fixtureId, ct) ?? throw FixtureNotFound();
        var state = await MotmStateAsync(fixture, ct);
        var candidates = await CandidatesAsync(fixtureId, ct);
        long? myVote = viewer.Id is { } me
            ? await db.ScalarAsync<long?>("SELECT player_id FROM social.motm_votes WHERE fixture_id = @fixtureId AND user_id = @me ORDER BY id DESC LIMIT 1", new { fixtureId, me }, ct)
            : null;
        var (total, counted) = await VoteCountsAsync("motm_votes", "fixture_id", fixtureId, ct);
        var show = state.Result is not null || myVote is not null;
        var tally = show ? AwardRules.Tally(counted) : null;
        var teams = candidates.GroupBy(c => (c.TeamId, c.TeamName))
            .OrderBy(g => g.Key.TeamId == fixture.HomeTeamId ? 0 : g.Key.TeamId == fixture.AwayTeamId ? 1 : 2)
            .Select(g => new AwardTeamView(g.Key.TeamId, g.Key.TeamName, g.Select(c => WithVotes(c, tally)).ToList())).ToList();
        return new MotmView(fixtureId, candidates.Count > 0, state.Open && candidates.Count > 0, state.OpensAt, state.ClosesAt, myVote, total,
            counted.Values.Sum(), show, teams, state.Result, MatchStats.InfoLine);
    }

    public async Task<MotmView> VoteMotmAsync(int fixtureId, int me, long playerId, CancellationToken ct)
    {
        await RequireSchemaAsync(ct);
        var fixture = await football.GetAsync(fixtureId, ct) ?? throw FixtureNotFound();
        var state = await MotmStateAsync(fixture, ct);
        if (state.Result is not null) throw ApiProblem.Conflict("motm_closed", "Man of the Match voting has closed.");
        if (state.OpensAt is null) throw ApiProblem.Conflict("motm_not_open", "Man of the Match voting opens at full time.");
        var candidates = await CandidatesAsync(fixtureId, ct);
        if (candidates.Count == 0) throw ApiProblem.Conflict("motm_unavailable", "There are no lineups for this match, so there's no Man of the Match vote.");
        if (!state.Open) throw ApiProblem.Conflict("motm_closed", "Man of the Match voting has closed.");
        if (candidates.All(c => c.PlayerId != playerId)) throw ApiProblem.BadRequest("invalid_player", "That player didn't play in this match.");
        try
        {
            await ledger.InSignedTransactionAsync(async tx =>
            {
                var id = await tx.ScalarAsync<long>("SELECT nextval('social.motm_votes_id_seq')", null, ct);
                var at = Timestamps.Now(time);
                var entry = await ledger.AppendAsync(tx, Chains.Awards(fixtureId), RecordTypes.MotmVote, id, Records.MotmVote(id, fixtureId, me, playerId, at), at, ct);
                await tx.ExecuteAsync("""
                    INSERT INTO social.motm_votes (id, fixture_id, user_id, player_id, created_at, content_hash, signature, key_id, ledger_seq)
                    VALUES (@id, @fixtureId, @me, @playerId, @at, @hash, @signature, @keyId, @seq)
                    """, new { id, fixtureId, me, playerId, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
                return id;
            }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            throw ApiProblem.Conflict("motm_closed", "Man of the Match voting has closed.");
        }
        return await MotmAsync(fixtureId, Viewer.Of(me), ct);
    }

    private sealed record WindowState(bool Open, DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, AwardResultView? Result);

    /// <summary>Opens at full time (as first seen), closes Social:MotmHours later; a result is taken once it has closed.</summary>
    private async Task<WindowState> MotmStateAsync(FixtureFacts fixture, CancellationToken ct)
    {
        var result = await LoadResultAsync("motm_results", "fixture_id", fixture.Id, ct);
        var seen = MatchStates.IsFinished(fixture.StateId) ? await moments.ObserveAsync(fixture.Id, fixture.StateId, ct) : await moments.GetAsync(fixture.Id, ct);
        if (seen.Fulltime is not { } ft) return new WindowState(false, null, null, result);
        var closes = AwardRules.MotmClosesAt(ft, Rules.MotmHours);
        if (result is null && time.GetUtcNow() >= closes && (await CandidatesAsync(fixture.Id, ct)).Count > 0)
        {
            result = await CloseMotmAsync(fixture.Id, ct);
        }
        return new WindowState(result is null && time.GetUtcNow() < closes, ft, closes, result);
    }

    private async Task<AwardResultView?> CloseMotmAsync(int fixtureId, CancellationToken ct)
    {
        var (total, counted) = await VoteCountsAsync("motm_votes", "fixture_id", fixtureId, ct);
        var candidates = await CandidatesAsync(fixtureId, ct);
        var detail = Detail(AwardRules.Tally(counted), candidates);
        await WriteResultAsync("motm_results", "fixture_id", fixtureId, Chains.Awards(fixtureId), RecordTypes.MotmResult, total, counted.Values.Sum(), detail,
            (id, at, json) => Records.MotmResult(id, fixtureId, total, counted.Values.Sum(), json, at), ct);
        return await LoadResultAsync("motm_results", "fixture_id", fixtureId, ct);
    }

    /// <summary>
    /// The players who played: the starting XI plus substitutes who came on (from substitution events). Their stat line:
    /// goals (incl. penalties), assists (goal events naming them), yellow and red cards. Overturned or withdrawn events
    /// are left out.
    /// </summary>
    public async Task<IReadOnlyList<AwardCandidateView>> CandidatesAsync(int fixtureId, CancellationToken ct) =>
        await db.QueryAsync("""
            WITH events AS (
                SELECT * FROM football.match_events WHERE fixture_id = @fixtureId AND COALESCE(rescinded, false) = false AND withdrawn_at IS NULL
            ),
            played AS (
                SELECT DISTINCT ON (l.sportmonks_player_id) l.sportmonks_player_id AS player_id, l.player_name, l.team_id, l.jersey_number,
                       (l.type_id = @starter) AS starter
                FROM football.player_lineups l
                WHERE l.fixture_id = @fixtureId AND l.sportmonks_player_id IS NOT NULL
                  AND (l.type_id = @starter
                       OR (l.type_id = @bench AND EXISTS (SELECT 1 FROM events e WHERE e.type_id = @substitution AND e.sportmonks_player_id = l.sportmonks_player_id)))
                ORDER BY l.sportmonks_player_id, (l.type_id = @starter) DESC, l.id
            )
            SELECT p.player_id, COALESCE(pl.display_name, pl.common_name, p.player_name, 'Player') AS name, pl.image_path, p.team_id, t.name AS team_name,
                   p.jersey_number, p.starter,
                   (SELECT count(*) FROM events e WHERE e.sportmonks_player_id = p.player_id AND e.type_id = ANY(@goals))::int AS goals,
                   (SELECT count(*) FROM events e WHERE e.sportmonks_related_player_id = p.player_id AND e.type_id = @goal)::int AS assists,
                   (SELECT count(*) FROM events e WHERE e.sportmonks_player_id = p.player_id AND e.type_id = @yellow)::int AS yellows,
                   (SELECT count(*) FROM events e WHERE e.sportmonks_player_id = p.player_id AND e.type_id = ANY(@reds))::int AS reds
            FROM played p
            LEFT JOIN football.players pl ON pl.sportmonks_player_id = p.player_id
            LEFT JOIN football.teams t ON t.id = p.team_id
            ORDER BY p.team_id, p.starter DESC, p.jersey_number NULLS LAST, p.player_id
            """, new
            {
                fixtureId, starter = SportmonksCodes.LineupTypes.StartingXi, bench = SportmonksCodes.LineupTypes.Bench, substitution = EventTypes.Substitution,
                goals = new[] { EventTypes.Goal, EventTypes.PenaltyScored }, goal = EventTypes.Goal, yellow = EventTypes.YellowCard,
                reds = new[] { EventTypes.RedCard, EventTypes.SecondYellowRed },
            }, r => new AwardCandidateView(r.Get<long>("player_id"), r.Get<string>("name"), r.Get<string?>("image_path"), r.Opt<int>("team_id"),
                r.Get<string?>("team_name"), r.Opt<short>("jersey_number"), r.Get<bool>("starter"), r.Get<int>("goals"), r.Get<int>("assists"),
                r.Get<int>("yellows"), r.Get<int>("reds"), null, null), ct);

    // ---- Man of the Weekend --------------------------------------------------------------------------------------------

    public async Task<MotwView> MotwAsync(int gameweekId, Viewer viewer, CancellationToken ct)
    {
        await RequireSchemaAsync(ct);
        var round = await RoundAsync(gameweekId, ct);
        long? myVote = viewer.Id is { } me
            ? await db.ScalarAsync<long?>("SELECT player_id FROM social.motw_votes WHERE gameweek_id = @gameweekId AND user_id = @me ORDER BY id DESC LIMIT 1", new { gameweekId, me }, ct)
            : null;
        var (total, counted) = await VoteCountsAsync("motw_votes", "gameweek_id", gameweekId, ct);
        var show = round.Result is not null || myVote is not null;
        var tally = show ? AwardRules.Tally(counted) : null;
        return new MotwView(gameweekId, round.Name, round.Number, round.Candidates.Count > 0, round.Open, round.OpensAt, round.ClosesAt, myVote, total,
            counted.Values.Sum(), show, round.Candidates.Select(c => WithVotes(c, tally)).ToList(), round.Result);
    }

    public async Task<MotwView> VoteMotwAsync(int gameweekId, int me, long playerId, CancellationToken ct)
    {
        await RequireSchemaAsync(ct);
        var round = await RoundAsync(gameweekId, ct);
        if (round.Result is not null) throw ApiProblem.Conflict("motw_closed", "Man of the Weekend voting has closed.");
        if (round.OpensAt is null || time.GetUtcNow() < round.OpensAt) throw ApiProblem.Conflict("motw_not_open", "Man of the Weekend voting hasn't opened yet.");
        if (round.Candidates.Count == 0) throw ApiProblem.Conflict("motw_unavailable", "This round has no Man of the Match winners to vote on.");
        if (!round.Open) throw ApiProblem.Conflict("motw_closed", "Man of the Weekend voting has closed.");
        if (round.Candidates.All(c => c.PlayerId != playerId)) throw ApiProblem.BadRequest("invalid_player", "That player isn't up for Man of the Weekend.");
        try
        {
            await ledger.InSignedTransactionAsync(async tx =>
            {
                var id = await tx.ScalarAsync<long>("SELECT nextval('social.motw_votes_id_seq')", null, ct);
                var at = Timestamps.Now(time);
                var entry = await ledger.AppendAsync(tx, Chains.Motw(gameweekId), RecordTypes.MotwVote, id, Records.MotwVote(id, gameweekId, me, playerId, at), at, ct);
                await tx.ExecuteAsync("""
                    INSERT INTO social.motw_votes (id, gameweek_id, user_id, player_id, created_at, content_hash, signature, key_id, ledger_seq)
                    VALUES (@id, @gameweekId, @me, @playerId, @at, @hash, @signature, @keyId, @seq)
                    """, new { id, gameweekId, me, playerId, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
                return id;
            }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            throw ApiProblem.Conflict("motw_closed", "Man of the Weekend voting has closed.");
        }
        return await MotwAsync(gameweekId, Viewer.Of(me), ct);
    }

    private sealed record RoundState(string? Name, int? Number, IReadOnlyList<AwardCandidateView> Candidates, bool Open, DateTimeOffset? OpensAt,
        DateTimeOffset? ClosesAt, AwardResultView? Result);

    /// <summary>
    /// The round: its fixtures (current gameweek assignment), their Man of the Match results, when voting opens (every
    /// result closed, or Social:MotwMaxWaitHours after the last full time) and closes (Social:MotwHours later).
    /// </summary>
    private async Task<RoundState> RoundAsync(int gameweekId, CancellationToken ct)
    {
        var gw = await db.SingleAsync("SELECT id, name, number FROM app.gameweeks WHERE id = @gameweekId", new { gameweekId },
            r => (Name: r.Get<string?>("name"), Number: r.Opt<short>("number")), ct);
        if (gw == default) throw ApiProblem.NotFound("gameweek_not_found", "There's no gameweek with that id.");
        var fixtures = await db.QueryAsync("""
            SELECT f.id, f.state_id FROM football.fixtures f
            WHERE (SELECT a.gameweek_id FROM app.fixture_gameweek_assignments a WHERE a.fixture_id = f.id ORDER BY a.id DESC LIMIT 1) = @gameweekId
            """, new { gameweekId }, r => (Id: r.Get<int>("id"), State: r.Opt<short>("state_id")), ct);

        var fullTimes = new List<DateTimeOffset>();
        var results = new List<(int FixtureId, AwardResultView Result)>();
        foreach (var f in fixtures)
        {
            if (await football.GetAsync(f.Id, ct) is not { } facts) continue;
            var state = await MotmStateAsync(facts, ct);   // records full time and closes due results
            if (state.OpensAt is { } ft) fullTimes.Add(ft);
            if (state.Result is { } r) results.Add((f.Id, r));
        }
        var result = await LoadResultAsync("motw_results", "gameweek_id", gameweekId, ct);
        var opensAt = AwardRules.MotwOpensAt(fixtures.Count > 0 && results.Count == fixtures.Count, results.Count == 0 ? null : results.Max(r => r.Result.ClosedAt),
            fullTimes.Count == 0 ? null : fullTimes.Max(), Rules.MotwMaxWaitHours);
        var candidates = new List<AwardCandidateView>();
        foreach (var (fixtureId, r) in results)
        {
            var players = await CandidatesAsync(fixtureId, ct);
            foreach (var w in r.Winners)
            {
                if (players.FirstOrDefault(p => p.PlayerId == w.PlayerId) is { } p) candidates.Add(p with { FixtureId = fixtureId });
                else candidates.Add(new AwardCandidateView(w.PlayerId, w.Name, null, w.TeamId, w.TeamName, null, true, 0, 0, 0, 0, null, null) { FixtureId = fixtureId });
            }
        }
        candidates = candidates.GroupBy(c => c.PlayerId).Select(g => g.First()).ToList();
        DateTimeOffset? closesAt = opensAt is { } o ? AwardRules.MotwClosesAt(o, Rules.MotwHours) : null;
        var now = time.GetUtcNow();
        if (result is null && closesAt is { } c && now >= c && candidates.Count > 0)
        {
            var (total, counted) = await VoteCountsAsync("motw_votes", "gameweek_id", gameweekId, ct);
            var detail = Detail(AwardRules.Tally(counted), candidates);
            await WriteResultAsync("motw_results", "gameweek_id", gameweekId, Chains.Motw(gameweekId), RecordTypes.MotwResult, total, counted.Values.Sum(), detail,
                (id, at, json) => Records.MotwResult(id, gameweekId, total, counted.Values.Sum(), json, at), ct);
            result = await LoadResultAsync("motw_results", "gameweek_id", gameweekId, ct);
        }
        var open = result is null && opensAt is { } start && now >= start && closesAt is { } end && now < end && candidates.Count > 0;
        return new RoundState(gw.Name, gw.Number, candidates, open, opensAt, closesAt, result);
    }

    // ---- Hall of fame ----------------------------------------------------------------------------------------------------

    public async Task<HallOfFameView> HallOfFameAsync(int? seasonId, CancellationToken ct)
    {
        await RequireSchemaAsync(ct);
        var motm = await db.QueryAsync("""
            SELECT r.fixture_id, r.detail, r.closed_at, COALESCE(h.name, 'Home') || ' v ' || COALESCE(a.name, 'Away') AS label
            FROM social.motm_results r JOIN football.fixtures f ON f.id = r.fixture_id
            LEFT JOIN football.teams h ON h.id = f.home_team_id LEFT JOIN football.teams a ON a.id = f.away_team_id
            WHERE (@seasonId::integer IS NULL OR f.season_id = @seasonId::integer)
            """, new { seasonId }, r => (FixtureId: r.Get<int>("fixture_id"), Detail: Parse(r.Get<string>("detail")), ClosedAt: r.Get<DateTimeOffset>("closed_at"),
                Label: r.Get<string>("label")), ct);
        var motw = await schema.GameweeksAsync(ct)
            ? await db.QueryAsync("""
                SELECT r.gameweek_id, r.detail, r.closed_at, g.name FROM social.motw_results r JOIN app.gameweeks g ON g.id = r.gameweek_id
                WHERE (@seasonId::integer IS NULL OR g.season_id = @seasonId::integer)
                """, new { seasonId }, r => (GameweekId: r.Get<int>("gameweek_id"), Detail: Parse(r.Get<string>("detail")), ClosedAt: r.Get<DateTimeOffset>("closed_at"),
                    Label: r.Get<string?>("name")), ct)
            : [];
        var entries = motm.SelectMany(m => m.Detail.Winners.Select(w => new HallOfFameEntry("motm", w.PlayerId, w.Name, w.TeamId, w.TeamName, m.FixtureId, null,
                m.Label, m.ClosedAt, m.Detail.Winners.Count > 1)))
            .Concat(motw.SelectMany(m => m.Detail.Winners.Select(w => new HallOfFameEntry("motw", w.PlayerId, w.Name, w.TeamId, w.TeamName, w.FixtureId, m.GameweekId,
                m.Label, m.ClosedAt, m.Detail.Winners.Count > 1))))
            .OrderByDescending(e => e.ClosedAt).ThenBy(e => e.Award).ThenBy(e => e.PlayerId).ToList();
        var players = entries.GroupBy(e => e.PlayerId)
            .Select(g => new HallOfFamePlayer(g.Key, g.First().Name, g.First().TeamName, g.Count(e => e.Award == "motm"), g.Count(e => e.Award == "motw")))
            .OrderByDescending(p => p.Motw).ThenByDescending(p => p.Motm).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
        return new HallOfFameView(seasonId, entries, players);
    }

    /// <summary>One background pass: records full times and closes the Man of the Match and Man of the Weekend votes that are due.</summary>
    public async Task<int> PassAsync(int lookbackDays, CancellationToken ct)
    {
        if (!await schema.HalftimeAwardsAsync(ct)) return 0;
        var fixtures = await db.QueryAsync("""
            SELECT f.id FROM football.fixtures f
            WHERE f.starting_at <= now() AND f.starting_at >= now() - make_interval(days => @lookbackDays) AND f.state_id IN (5, 7, 8)
              AND NOT EXISTS (SELECT 1 FROM social.motm_results r WHERE r.fixture_id = f.id)
            LIMIT 200
            """, new { lookbackDays }, r => r.Get<int>("id"), ct);
        var n = 0;
        foreach (var id in fixtures)
        {
            if (await football.GetAsync(id, ct) is { } facts && (await MotmStateAsync(facts, ct)).Result is not null) n++;
        }
        if (await schema.GameweeksAsync(ct))
        {
            var rounds = await db.QueryAsync("""
                SELECT DISTINCT (SELECT a.gameweek_id FROM app.fixture_gameweek_assignments a WHERE a.fixture_id = f.id ORDER BY a.id DESC LIMIT 1) AS gameweek_id
                FROM football.fixtures f
                WHERE f.starting_at <= now() AND f.starting_at >= now() - make_interval(days => @days)
                """, new { days = lookbackDays + (Rules.MotwMaxWaitHours + Rules.MotwHours) / 24 + 1 }, r => r.Opt<int>("gameweek_id"), ct);
            foreach (var gw in rounds.OfType<int>())
            {
                if (await db.ScalarAsync<long?>("SELECT id FROM social.motw_results WHERE gameweek_id = @gw", new { gw }, ct) is null)
                {
                    await RoundAsync(gw, ct);
                }
            }
        }
        return n;
    }

    // ---- Shared ----------------------------------------------------------------------------------------------------------

    /// <summary>Total votes (latest per fan) and the counted ones per player (accounts old enough when they voted).</summary>
    private async Task<(int Total, IReadOnlyDictionary<long, int> Counted)> VoteCountsAsync(string table, string key, int keyValue, CancellationToken ct)
    {
        var rows = await db.QueryAsync($"""
            WITH latest AS (
                SELECT DISTINCT ON (v.user_id) v.user_id, v.player_id, v.created_at
                FROM social.{table} v WHERE v.{key} = @keyValue
                ORDER BY v.user_id, v.id DESC
            )
            SELECT l.player_id, (u.created_at <= l.created_at - make_interval(hours => @minAge)) AS counted
            FROM latest l JOIN app.users u ON u.id = l.user_id
            """, new { keyValue, minAge = Rules.PickMinAccountAgeHours }, r => (Player: r.Get<long>("player_id"), Counted: r.Get<bool>("counted")), ct);
        return (rows.Count, rows.Where(r => r.Counted).GroupBy(r => r.Player).ToDictionary(g => g.Key, g => g.Count()));
    }

    private static AwardCandidateView WithVotes(AwardCandidateView c, AwardTally? tally)
    {
        if (tally is null) return c;
        var standing = tally.Standings.FirstOrDefault(s => s.PlayerId == c.PlayerId);
        return c with { Votes = standing?.Votes ?? 0, Pct = standing?.Pct ?? 0 };
    }

    private static AwardDetail Detail(AwardTally tally, IReadOnlyList<AwardCandidateView> candidates)
    {
        AwardPlaceView Place(AwardStanding s)
        {
            var c = candidates.FirstOrDefault(x => x.PlayerId == s.PlayerId);
            return new AwardPlaceView(s.PlayerId, c?.Name ?? "Player", c?.TeamId, c?.TeamName, s.Votes, s.Pct) { FixtureId = c?.FixtureId };
        }
        return new AwardDetail(tally.Standings.Where(s => tally.Winners.Contains(s.PlayerId)).Select(Place).ToList(), tally.Top3.Select(Place).ToList());
    }

    private async Task WriteResultAsync(string table, string key, int keyValue, string chain, string recordType, int total, int counted, AwardDetail detail,
        Func<long, DateTimeOffset, string, CanonicalRecord> record, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(detail, Json);
        try
        {
            await ledger.InSignedTransactionAsync(async tx =>
            {
                await LedgerWriter.LockChainAsync(tx, chain, ct);
                if (await tx.ScalarAsync<long?>($"SELECT id FROM social.{table} WHERE {key} = @keyValue", new { keyValue }, ct) is not null) return 0L;
                var id = await tx.ScalarAsync<long>($"SELECT nextval('social.{table}_id_seq')", null, ct);
                var at = Timestamps.Now(time);
                var entry = await ledger.AppendAsync(tx, chain, recordType, id, record(id, at, json), at, ct);
                await tx.ExecuteAsync($"""
                    INSERT INTO social.{table} (id, {key}, total_votes, counted_total, detail, closed_at, content_hash, signature, key_id, ledger_seq)
                    VALUES (@id, @keyValue, @total, @counted, @json, @at, @hash, @signature, @keyId, @seq)
                    """, new { id, keyValue, total, counted, json, at, hash = entry.ContentHash, signature = entry.Signature, keyId = entry.KeyId, seq = entry.Seq }, ct);
                return id;
            }, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // Another request or instance closed it first.
        }
    }

    private async Task<AwardResultView?> LoadResultAsync(string table, string key, int keyValue, CancellationToken ct) =>
        await db.SingleAsync($"SELECT id, detail, closed_at FROM social.{table} WHERE {key} = @keyValue", new { keyValue },
            r =>
            {
                var d = Parse(r.Get<string>("detail"));
                return new AwardResultView(d.Winners, d.Top3, r.Get<DateTimeOffset>("closed_at"), r.Get<long>("id"));
            }, ct);

    private static AwardDetail Parse(string json) => JsonSerializer.Deserialize<AwardDetail>(json, Json)!;

    private async Task RequireSchemaAsync(CancellationToken ct)
    {
        if (!await schema.HalftimeAwardsAsync(ct)) throw HalftimeService.SchemaNotReady();
    }

    private static ApiProblem FixtureNotFound() => ApiProblem.NotFound("fixture_not_found", "There's no fixture with that id.");
}
