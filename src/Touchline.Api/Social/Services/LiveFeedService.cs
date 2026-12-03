using System.Collections.Concurrent;
using Touchline.Api.Social.Data;
using Touchline.Social.Core.Football;

namespace Touchline.Api.Social.Services;

/// <summary>The "LiveFeed" section.</summary>
public sealed class LiveFeedOptions
{
    public const string SectionName = "Social:LiveFeed";

    /// <summary>Run the background pump (tests turn it off and run passes themselves).</summary>
    public bool Enabled { get; set; } = true;

    public int PollSeconds { get; set; } = 10;
}

/// <summary>
/// One pass of the live feed: reads football.fixtures and football.match_events (written by touchline-sync; this
/// service never calls the sync) for fixtures that are live, kicked off in the last 4 hours or kick off in the next
/// 15 minutes, turns new or changed events and state changes into feed lines (Core LiveFeed), inserts them with
/// ON CONFLICT (source_key) DO NOTHING, and broadcasts only the rows actually inserted, so each happening is
/// announced once even across passes and instances.
/// </summary>
public sealed class LiveFeedService(Db db, LiveBroadcaster broadcast, ILogger<LiveFeedService> logger)
{
    /// <summary>States in which a fixture is in play or in a break (touchline-api SportmonksCodes.MatchStates.Live, plus interrupted).</summary>
    public static readonly short[] LiveStates = [2, 3, 4, 6, 9, 18, 21, 22, 23, 25];

    /// <summary>Events are re-read with this overlap, so a row committed late with an older updated_at isn't missed.</summary>
    public static readonly TimeSpan Overlap = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<int, DateTimeOffset> _since = new();

    public sealed record PassResult(int Fixtures, int Inserted);

    private sealed record FixtureRow(int Id, short? StateId, short? HomeScore, short? AwayScore, string Home, string Away);

    public async Task<PassResult> RunPassAsync(CancellationToken ct)
    {
        var fixtures = await db.QueryAsync("""
            SELECT f.id, f.state_id, f.home_score, f.away_score, COALESCE(h.name, 'Home') AS home, COALESCE(a.name, 'Away') AS away
            FROM football.fixtures f
            LEFT JOIN football.teams h ON h.id = f.home_team_id
            LEFT JOIN football.teams a ON a.id = f.away_team_id
            WHERE f.state_id = ANY(@live)
               OR f.starting_at BETWEEN now() - interval '4 hours' AND now() + interval '15 minutes'
            """, new { live = LiveStates }, r => new FixtureRow(r.Get<int>("id"), r.Opt<short>("state_id"), r.Opt<short>("home_score"),
                r.Opt<short>("away_score"), r.Get<string>("home"), r.Get<string>("away")), ct);

        var inserted = 0;
        foreach (var fixture in fixtures)
        {
            try
            {
                inserted += await FixturePassAsync(fixture, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad fixture never stops the others.
                logger.LogError(ex, "Live feed: fixture {FixtureId} failed this pass", fixture.Id);
            }
        }
        return new PassResult(fixtures.Count, inserted);
    }

    private async Task<int> FixturePassAsync(FixtureRow fixture, CancellationToken ct)
    {
        var since = _since.TryGetValue(fixture.Id, out var s) ? s - Overlap : DateTimeOffset.UnixEpoch;
        var events = await db.QueryAsync("""
            SELECT e.id, e.fixture_id, e.type_id, e.team_id, t.name AS team_name, e.player_name, e.related_player_name,
                   e.minute, e.extra_minute, e.addition, COALESCE(e.rescinded, false) AS rescinded, e.updated_at
            FROM football.match_events e
            LEFT JOIN football.teams t ON t.id = e.team_id
            WHERE e.fixture_id = @fixtureId AND e.updated_at > @since
            ORDER BY e.minute NULLS FIRST, e.extra_minute NULLS FIRST, e.sort_order NULLS LAST, e.id
            """, new { fixtureId = fixture.Id, since }, r => (Facts: new MatchEventFacts(
                r.Get<int>("id"), r.Get<int>("fixture_id"), r.Get<short>("type_id"), r.Opt<int>("team_id"), r.Get<string?>("team_name"),
                r.Get<string?>("player_name"), r.Get<string?>("related_player_name"), r.Opt<short>("minute"), r.Opt<short>("extra_minute"),
                r.Get<string?>("addition"), r.Get<bool>("rescinded")), UpdatedAt: r.Get<DateTimeOffset>("updated_at")), ct);

        var items = new List<FeedItem>();
        foreach (var (facts, _) in events)
        {
            // A rescinded event gets its "Overturned: ..." line. Its original line is announced only if it was seen
            // before it was rescinded; a goal first seen already ruled out isn't announced as a goal.
            var item = facts.Rescinded ? LiveFeed.Rescinded(facts) : LiveFeed.FromEvent(facts);
            if (item is not null) items.Add(item);
        }
        if (LiveFeed.FromState(fixture.Id, fixture.StateId, fixture.Home, fixture.Away, fixture.HomeScore, fixture.AwayScore) is { } state)
        {
            items.Add(state);
        }

        var inserted = 0;
        List<long>? roomIds = null;
        foreach (var item in items)
        {
            var row = await db.SingleAsync("""
                INSERT INTO social.live_feed (fixture_id, source_key, kind, minute, extra_minute, team_id, text, home_score, away_score)
                VALUES (@fixtureId, @key, @kind, @minute, @extra, @teamId, @text, @home, @away)
                ON CONFLICT (source_key) DO NOTHING
                RETURNING id, fixture_id, kind, minute, extra_minute, team_id, text, home_score, away_score, created_at
                """, new
                {
                    fixtureId = fixture.Id, key = item.SourceKey, kind = item.Kind, minute = item.Minute, extra = item.ExtraMinute,
                    teamId = item.TeamId, text = item.Text, home = fixture.HomeScore, away = fixture.AwayScore,
                }, RoomService.MapFeed, ct);
            if (row is null) continue;   // already announced
            inserted++;
            roomIds ??= await db.QueryAsync("SELECT id FROM social.rooms WHERE fixture_id = @fixtureId AND NOT is_hidden",
                new { fixtureId = fixture.Id }, r => r.Get<long>("id"), ct);
            var score = new ScoreView(fixture.HomeScore, fixture.AwayScore, fixture.StateId);
            foreach (var roomId in roomIds)
            {
                await broadcast.FeedAsync(new FeedEvent(roomId, row, score), ct);
            }
        }

        if (events.Count > 0) _since[fixture.Id] = events.Max(e => e.UpdatedAt);
        return inserted;
    }
}

/// <summary>The pump's state for GET /api/v1/social/health ("liveFeed").</summary>
public sealed class LiveFeedStatus(TimeProvider time, Microsoft.Extensions.Options.IOptions<LiveFeedOptions> options) : IHealthContributor
{
    private DateTimeOffset? _lastPass;
    private string? _lastError;
    private long _announced;

    public string Name => "liveFeed";

    public void Passed(int inserted)
    {
        _lastPass = time.GetUtcNow();
        _lastError = null;
        Interlocked.Add(ref _announced, inserted);
    }

    public void Failed(Exception ex) => _lastError = ex.GetType().Name;

    public Task<object?> ReportAsync(CancellationToken ct) => Task.FromResult<object?>(new
    {
        enabled = options.Value.Enabled,
        lastPassAt = _lastPass,
        lagSeconds = _lastPass is { } at ? (int?)Math.Round((time.GetUtcNow() - at).TotalSeconds) : null,
        lastError = _lastError,
        itemsAnnounced = Interlocked.Read(ref _announced),
    });
}
