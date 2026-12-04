using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Touchline.Api.Social.Services;
using Touchline.Social.Core.Football;
using Touchline.Social.Core.Integrity;
using Touchline.Api.Tests.Social.Support;

namespace Touchline.Api.Tests.Social.Db;

/// <summary>Records what would be pushed to rooms.</summary>
public sealed class RecordingBroadcaster : LiveBroadcaster
{
    public ConcurrentQueue<object> Events { get; } = new();

    public override Task MessageAsync(MessageView message, CancellationToken ct) { Events.Enqueue(message); return Task.CompletedTask; }

    public override Task ReactionAsync(ReactionEvent reaction, CancellationToken ct) { Events.Enqueue(reaction); return Task.CompletedTask; }

    public override Task FeedAsync(FeedEvent feed, CancellationToken ct) { Events.Enqueue(feed); return Task.CompletedTask; }

    public override Task MessageHiddenAsync(MessageHiddenEvent hidden, CancellationToken ct) { Events.Enqueue(hidden); return Task.CompletedTask; }

    public override Task RoomHiddenAsync(RoomHiddenEvent hidden, CancellationToken ct) { Events.Enqueue(hidden); return Task.CompletedTask; }

    public override Task MessageRemovedAsync(MessageRemovedEvent removed, CancellationToken ct) { Events.Enqueue(removed); return Task.CompletedTask; }

    public override Task RoomUpdatedAsync(RoomUpdatedEvent updated, CancellationToken ct) { Events.Enqueue(updated); return Task.CompletedTask; }
}

[Collection(DbCollection.Name)]
public sealed class LiveRoomsTests(PostgresFixture db)
{
    private SocialApiFactory Api => db.Api;

    /// <summary>A fixture whose room is open now (kickoff in an hour; chat opens 3 hours before).</summary>
    private Task<TestFixture> OpenFixture() => db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));

    private async Task<long> PublicRoom(int fixtureId) =>
        (await Api.GetJson($"/api/v1/social/fixtures/{fixtureId}/rooms", await db.VisitorAsync())).Expect(HttpStatusCode.OK).Body[0].Long("id");

    [SkippableFact]
    public async Task Each_fixture_has_one_public_room()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1), home: "Sundowns", away: "Stellenbosch");
        var visitor = await db.VisitorAsync();
        var rooms = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Task.Run(() => Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", visitor))));
        var room = rooms[0].Expect(HttpStatusCode.OK).Body[0];
        Assert.Single(rooms.Select(r => r.Body[0].Long("id")).Distinct());
        Assert.Equal("public", room.Str("kind"));
        Assert.Equal("Sundowns v Stellenbosch", room.Str("name"));
        Assert.Equal("open", room.Str("phase"));
        Assert.True(room.IsNull("inviteCode"));
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM social.rooms WHERE fixture_id = $1 AND kind = 'public'", fixture.Id));
        Assert.Equal("fixture_not_found", (await Api.GetJson("/api/v1/social/fixtures/2147483000/rooms")).Expect(HttpStatusCode.NotFound).Code);
    }

    [SkippableFact]
    public async Task Private_rooms_join_by_code_and_refuse_non_members()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await OpenFixture();
        var owner = await db.NewUserAsync();
        var friend = await db.NewUserAsync();
        var stranger = await db.NewUserAsync();

        var room = (await Api.PostJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", new { name = "Res watch party" }, owner.Token)).Expect(HttpStatusCode.Created).Body;
        var code = room.Str("inviteCode")!;
        Assert.Matches("^[A-HJ-NP-Z2-9]{8}$", code);
        Assert.True(room.Bool("isOwner"));
        var roomId = room.Long("id");

        Assert.Equal("not_a_member", (await Api.GetJson($"/api/v1/social/rooms/{roomId}", stranger.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("not_a_member", (await Api.GetJson($"/api/v1/social/rooms/{roomId}/messages", stranger.Token)).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("not_a_member", (await Api.GetJson($"/api/v1/social/rooms/{roomId}/feed")).Expect(HttpStatusCode.Forbidden).Code);
        Assert.Equal("not_a_member", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "let me in" }, stranger.Token)).Expect(HttpStatusCode.Forbidden).Code);

        var joined = (await Api.PostJson("/api/v1/social/rooms/join", new { code = code.ToLowerInvariant().Insert(4, "-") }, friend.Token)).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(roomId, joined.Long("id"));
        Assert.False(joined.Bool("isOwner"));
        Assert.Equal(code, joined.Str("inviteCode"));
        (await Api.PostJson("/api/v1/social/rooms/join", new { code }, friend.Token)).Expect(HttpStatusCode.OK);   // joining twice is fine

        var mine = (await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", friend.Token)).Body;
        Assert.Equal(["public", "private"], mine.EnumerateArray().Select(r => r.Str("kind")));
        Assert.Single((await Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", stranger.Token)).Body.EnumerateArray());

        Assert.Equal("room_not_found", (await Api.PostJson("/api/v1/social/rooms/join", new { code = "AAAAAAAA" }, friend.Token)).Expect(HttpStatusCode.NotFound).Code);
        Assert.Equal("room_not_found", (await Api.PostJson("/api/v1/social/rooms/join", new { code = "short" }, friend.Token)).Expect(HttpStatusCode.NotFound).Code);
    }

    [SkippableFact]
    public async Task Private_rooms_are_limited_per_owner_per_fixture()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await OpenFixture();
        var owner = await db.NewUserAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => Task.Run(() =>
            Api.PostJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", new { name = $"Room {i}" }, owner.Token))));
        Assert.Equal(3, results.Count(r => r.Status == HttpStatusCode.Created));
        Assert.All(results.Where(r => r.Status != HttpStatusCode.Created), r => Assert.Equal("room_limit_reached", r.Code));
        Assert.Equal(3L, await db.ScalarAsync<long>("SELECT count(*) FROM social.rooms WHERE fixture_id = $1 AND owner_id = $2", fixture.Id, owner.Id));
    }

    [SkippableFact]
    public async Task Messages_are_signed_into_the_rooms_chain()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await OpenFixture();
        var roomId = await PublicRoom(fixture.Id);
        var a = await db.NewUserAsync();
        var b = await db.NewUserAsync();
        var first = (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "Come on Amakhosi!" }, a.Token)).Expect(HttpStatusCode.Created).Body;
        await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "Bucs all day", authorId = a.Id }, b.Token);

        Assert.Equal(a.Id, first.GetProperty("author").Int("userId"));
        var history = (await Api.GetJson($"/api/v1/social/rooms/{roomId}/messages")).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(["Bucs all day", "Come on Amakhosi!"], history.EnumerateArray().Select(m => m.Str("body")));
        Assert.Equal(b.Id, history[0].GetProperty("author").Int("userId"));
        var older = (await Api.GetJson($"/api/v1/social/rooms/{roomId}/messages?before={history[0].Long("id")}")).Body;
        Assert.Equal(["Come on Amakhosi!"], older.EnumerateArray().Select(m => m.Str("body")));

        var keys = Api.Services.GetRequiredService<IntegrityKeys>();
        var chain = await Api.Services.GetRequiredService<LedgerReader>().ChainAsync(Chains.Room(roomId));
        Assert.Equal(2, chain.Count);
        Assert.True(ChainVerifier.Verify(Chains.Room(roomId), chain, keys.Signing).Ok);
        var row = await db.ScalarAsync<string>("SELECT body FROM social.room_messages WHERE id = $1", first.Long("id"));
        var at = await db.ScalarAsync<DateTime>("SELECT created_at FROM social.room_messages WHERE id = $1", first.Long("id"));
        var hash = await db.ScalarAsync<byte[]>("SELECT content_hash FROM social.room_messages WHERE id = $1", first.Long("id"));
        Assert.Equal(hash, Records.RoomMessage(first.Long("id"), roomId, a.Id, row, new DateTimeOffset(at, TimeSpan.Zero)).Hash());
    }

    [SkippableFact]
    public async Task Rooms_are_read_only_outside_the_chat_window()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var user = await db.NewUserAsync();
        var finished = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(-6), state: 5, homeScore: 2, awayScore: 1);
        var later = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(5));
        var noKickoff = await db.NewFixtureAsync(null);

        var closedRoom = (await Api.GetJson($"/api/v1/social/fixtures/{finished.Id}/rooms", await db.VisitorAsync())).Body[0];
        Assert.Equal("closed", closedRoom.Str("phase"));
        Assert.Equal(2, closedRoom.GetProperty("score").Int("home"));
        Assert.Equal("room_closed", (await Api.PostJson($"/api/v1/social/rooms/{closedRoom.Long("id")}/messages", new { body = "late" }, user.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("room_closed", (await Api.PostJson($"/api/v1/social/rooms/{await PublicRoom(later.Id)}/messages", new { body = "early" }, user.Token)).Expect(HttpStatusCode.Conflict).Code);
        Assert.Equal("room_closed", (await Api.PostJson($"/api/v1/social/rooms/{await PublicRoom(noKickoff.Id)}/messages", new { body = "when?" }, user.Token)).Expect(HttpStatusCode.Conflict).Code);
        (await Api.GetJson($"/api/v1/social/rooms/{closedRoom.Long("id")}/messages")).Expect(HttpStatusCode.OK);
    }

    [SkippableFact]
    public async Task Messages_are_cleaned_filtered_limited_and_rate_limited()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var roomId = await PublicRoom((await OpenFixture()).Id);
        var user = await db.NewUserAsync();
        Assert.Equal("invalid_text", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = new string('x', 501) }, user.Token)).Expect(HttpStatusCode.BadRequest).Code);
        // Last: a hate term is a strike, and the fan is muted afterwards.
        Assert.Equal("blocked_content", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "ZZSLURTEST" }, user.Token)).Expect(HttpStatusCode.BadRequest).Code);

        var spammer = await db.NewUserAsync();
        for (var i = 0; i < 5; i++) (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = $"msg {i}" }, spammer.Token)).Expect(HttpStatusCode.Created);
        Assert.Equal("rate_limited", (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "6th" }, spammer.Token)).Expect(HttpStatusCode.TooManyRequests).Code);
    }

    [SkippableFact]
    public async Task Hidden_messages_are_placeholders()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var roomId = await PublicRoom((await OpenFixture()).Id);
        var user = await db.NewUserAsync();
        var id = (await Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "nasty" }, user.Token)).Body.Long("id");
        await db.ExecAsync("UPDATE social.room_messages SET is_hidden = true WHERE id = $1", id);
        var message = (await Api.GetJson($"/api/v1/social/rooms/{roomId}/messages")).Body.EnumerateArray().Single(m => m.Long("id") == id);
        Assert.True(message.Bool("isHidden"));
        Assert.True(message.IsNull("body"));
        Assert.True(message.IsNull("author"));
    }

    [SkippableFact]
    public async Task The_pump_turns_events_and_states_into_feed_lines_exactly_once()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var recorder = new RecordingBroadcaster();
        var api = db.CreateApi(services: s => s.Replace(ServiceDescriptor.Singleton<LiveBroadcaster>(recorder)));
        var feed = api.Services.GetRequiredService<LiveFeedService>();

        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddMinutes(-30), state: 2, homeScore: 1, awayScore: 0, home: "Chiefs", away: "Pirates");
        var publicRoom = await PublicRoom(fixture.Id);
        var owner = await db.NewUserAsync();
        var privateRoom = (await Api.PostJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", new { name = "Mates" }, owner.Token)).Body.Long("id");
        var goal = await NewEvent(fixture, EventTypes.Goal, "Ashley Du Preez", 23);
        await NewEvent(fixture, EventTypes.YellowCard, "Thalente Mbatha", 41, extra: 2, team: fixture.AwayTeamId);
        await NewEvent(fixture, 999, "Nobody", 44);   // a type with no line

        // Other tests' fixtures may be live too; count only this fixture's announcements.
        IEnumerable<FeedEvent> Mine() => recorder.Events.OfType<FeedEvent>().Where(e => e.Item.FixtureId == fixture.Id);

        await feed.RunPassAsync(CancellationToken.None);
        var lines = await FeedTexts(fixture.Id);
        Assert.Equal(["GOAL! Ashley Du Preez scores for Chiefs (23')", "Yellow card: Thalente Mbatha (Pirates) (41+2')", "Kick-off: Chiefs v Pirates"], lines);
        var announced = Mine().ToList();
        Assert.Equal(6, announced.Count);   // 3 lines to 2 rooms
        Assert.Equal([publicRoom, privateRoom], announced.Select(e => e.RoomId).Distinct().Order());
        Assert.All(announced, e => Assert.Equal((short?)1, e.Score.Home));

        // Run again: nothing new, nothing announced.
        await feed.RunPassAsync(CancellationToken.None);
        Assert.Equal(lines, await FeedTexts(fixture.Id));
        Assert.Equal(6, Mine().Count());

        // VAR rules the goal out, and the match reaches half-time.
        await db.ExecAsync("UPDATE football.match_events SET rescinded = true WHERE id = $1", goal);
        await db.ExecAsync("UPDATE football.fixtures SET state_id = 3, home_score = 0 WHERE id = $1", fixture.Id);
        await feed.RunPassAsync(CancellationToken.None);
        var after = await FeedTexts(fixture.Id);
        Assert.Equal(["Overturned: GOAL! Ashley Du Preez scores for Chiefs (23')", "Half-time: Chiefs 0-0 Pirates"], after.Skip(3));
        Assert.Equal(10, Mine().Count());

        await feed.RunPassAsync(CancellationToken.None);
        Assert.Equal(5, (await FeedTexts(fixture.Id)).Count);

        var rest = (await Api.GetJson($"/api/v1/social/rooms/{publicRoom}/feed")).Expect(HttpStatusCode.OK).Body;
        Assert.Equal(5, rest.GetArrayLength());
    }

    [SkippableFact]
    public async Task The_pump_ignores_fixtures_far_from_now()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var feed = Api.Services.GetRequiredService<LiveFeedService>();
        var old = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddDays(-2), state: 5, homeScore: 1, awayScore: 1);
        await NewEvent(old, EventTypes.Goal, "Old Goal", 10);
        await feed.RunPassAsync(CancellationToken.None);
        Assert.Empty(await FeedTexts(old.Id));
    }

    [SkippableFact]
    public async Task Health_reports_the_live_feed()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var body = (await Api.GetJson("/api/v1/social/health")).Expect(HttpStatusCode.OK).Body;
        Assert.False(body.GetProperty("liveFeed").Bool("enabled"));
    }

    private async Task<int> NewEvent(TestFixture fixture, short type, string player, short minute, short? extra = null, int? team = null) =>
        await db.ScalarAsync<int>("""
            INSERT INTO football.match_events (sportmonks_event_id, fixture_id, team_id, player_name, type_id, minute, extra_minute)
            VALUES ($1, $2, $3, $4, $5, $6, $7) RETURNING id
            """, PostgresFixture.Next(), fixture.Id, team ?? fixture.HomeTeamId, player, type, minute, extra);

    private async Task<List<string>> FeedTexts(int fixtureId)
    {
        var list = new List<string>();
        await using var conn = new Npgsql.NpgsqlConnection(db.Db.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand("SELECT text FROM social.live_feed WHERE fixture_id = $1 ORDER BY id", conn);
        cmd.Parameters.Add(new Npgsql.NpgsqlParameter { Value = fixtureId });
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(r.GetString(0));
        return list;
    }
}

/// <summary>The SignalR hub over a real WebSocket to the test server, with the token in the access_token query string.</summary>
[Collection(DbCollection.Name)]
public sealed class LiveHubTests(PostgresFixture db)
{
    private async Task<HubConnection> Connect(string? token, SocialApiFactory? api = null)
    {
        api ??= db.Api;
        var server = api.Server;
        var url = new Uri(server.BaseAddress, token is null ? "hubs/live" : $"hubs/live?access_token={Uri.EscapeDataString(token)}");
        var connection = new HubConnectionBuilder()
            .WithUrl(url, o =>
            {
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                o.WebSocketFactory = async (context, ct) => await server.CreateWebSocketClient().ConnectAsync(context.Uri, ct);
            })
            .Build();
        await connection.StartAsync();
        return connection;
    }

    private async Task<long> OpenPublicRoom()
    {
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        return (await db.Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", await db.VisitorAsync())).Body[0].Long("id");
    }

    /// <summary>
    /// SignalR sends a HubException to the client as "An unexpected error occurred invoking 'X' on the server.
    /// HubException: code: explanation"; the code is the word after "HubException: ".
    /// </summary>
    private static string HubCode(HubException e) =>
        System.Text.RegularExpressions.Regex.Match(e.Message, @"HubException: (\w+):") is { Success: true } m ? m.Groups[1].Value : e.Message;

    private static async Task<T> Within<T>(Task<T> task, int seconds = 10) =>
        await task.WaitAsync(TimeSpan.FromSeconds(seconds));

    [SkippableFact]
    public async Task Join_send_and_receive()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var roomId = await OpenPublicRoom();
        var alice = await db.NewUserAsync();
        var bongani = await db.NewUserAsync();
        await db.Api.PostJson($"/api/v1/social/rooms/{roomId}/messages", new { body = "earlier message" }, alice.Token);

        await using var a = await Connect(alice.Token);
        await using var b = await Connect(bongani.Token);
        var received = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        b.On<JsonElement>("message", m => received.TrySetResult(m));

        var joined = await a.InvokeAsync<JsonElement>("JoinRoom", roomId);
        Assert.Equal(roomId, joined.GetProperty("room").Long("id"));
        Assert.Equal("earlier message", joined.GetProperty("messages")[0].Str("body"));
        Assert.Equal(JsonValueKind.Array, joined.GetProperty("feed").ValueKind);
        await b.InvokeAsync<JsonElement>("JoinRoom", roomId);

        var sent = await a.InvokeAsync<JsonElement>("SendMessage", roomId, "Hello from the hub");
        var message = await Within(received.Task);
        Assert.Equal(sent.Long("id"), message.Long("id"));
        Assert.Equal("Hello from the hub", message.Str("body"));
        Assert.Equal(alice.Id, message.GetProperty("author").Int("userId"));
        Assert.Equal(alice.Id, await db.ScalarAsync<int>("SELECT author_id FROM social.room_messages WHERE id = $1", sent.Long("id")));
    }

    [SkippableFact]
    public async Task Reactions_are_broadcast_and_bad_keys_refused()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var roomId = await OpenPublicRoom();
        var user = await db.NewUserAsync();
        await using var conn = await Connect(user.Token);
        var reaction = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.On<JsonElement>("reaction", r => reaction.TrySetResult(r));
        await conn.InvokeAsync<JsonElement>("JoinRoom", roomId);

        await conn.InvokeAsync("React", roomId, "fire");
        var r = await Within(reaction.Task);
        Assert.Equal("fire", r.Str("key"));
        Assert.Equal(user.Id, r.Int("userId"));

        var bad = await Assert.ThrowsAsync<HubException>(() => conn.InvokeAsync("React", roomId, "<b>hi</b>"));
        Assert.Equal("invalid_reaction", HubCode(bad));
        // One per second: of five sent at once, at most two can land (if a window boundary falls between them).
        var burst = await Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            try { await conn.InvokeAsync("React", roomId, "clap"); return "ok"; }
            catch (HubException e) { return HubCode(e); }
        }));
        Assert.Contains("rate_limited", burst);
        Assert.True(burst.Count(m => m == "ok") <= 2);
    }

    [SkippableFact]
    public async Task A_private_room_refuses_a_non_member()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(1));
        var owner = await db.NewUserAsync();
        var stranger = await db.NewUserAsync();
        var roomId = (await db.Api.PostJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", new { name = "Private" }, owner.Token)).Body.Long("id");

        await using var conn = await Connect(stranger.Token);
        var ex = await Assert.ThrowsAsync<HubException>(() => conn.InvokeAsync<JsonElement>("JoinRoom", roomId));
        Assert.Equal("not_a_member", HubCode(ex));
        ex = await Assert.ThrowsAsync<HubException>(() => conn.InvokeAsync<JsonElement>("SendMessage", roomId, "sneaky"));
        Assert.Equal("not_a_member", HubCode(ex));

        await using var ownerConn = await Connect(owner.Token);
        await ownerConn.InvokeAsync<JsonElement>("JoinRoom", roomId);
    }

    [SkippableFact]
    public async Task A_closed_room_refuses_messages()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddHours(-8), state: 5, homeScore: 0, awayScore: 0);
        var roomId = (await db.Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", await db.VisitorAsync())).Body[0].Long("id");
        await using var conn = await Connect((await db.NewUserAsync()).Token);
        var joined = await conn.InvokeAsync<JsonElement>("JoinRoom", roomId);
        Assert.Equal("closed", joined.GetProperty("room").Str("phase"));
        var ex = await Assert.ThrowsAsync<HubException>(() => conn.InvokeAsync<JsonElement>("SendMessage", roomId, "too late"));
        Assert.Equal("room_closed", HubCode(ex));
    }

    [SkippableFact]
    public async Task Feed_lines_reach_joined_connections()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var fixture = await db.NewFixtureAsync(DateTimeOffset.UtcNow.AddMinutes(-10), state: 2, homeScore: 0, awayScore: 0, home: "Arrows", away: "Royal AM");
        var roomId = (await db.Api.GetJson($"/api/v1/social/fixtures/{fixture.Id}/rooms", await db.VisitorAsync())).Body[0].Long("id");
        await using var conn = await Connect((await db.NewUserAsync()).Token);
        var feed = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        conn.On<JsonElement>("feed", f => feed.TrySetResult(f));
        await conn.InvokeAsync<JsonElement>("JoinRoom", roomId);

        await db.Api.Services.GetRequiredService<LiveFeedService>().RunPassAsync(CancellationToken.None);
        var e = await Within(feed.Task);
        Assert.Equal(roomId, e.Long("roomId"));
        Assert.Equal("Kick-off: Arrows v Royal AM", e.GetProperty("item").Str("text"));
    }

    [SkippableFact]
    public async Task Connecting_needs_a_valid_token()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        await Assert.ThrowsAnyAsync<Exception>(() => Connect(null));
        await Assert.ThrowsAnyAsync<Exception>(() => Connect("not.a.token"));
        var expired = db.Tokens.Create(Guid.NewGuid(), null, expires: DateTime.UtcNow.AddMinutes(-5));
        await Assert.ThrowsAnyAsync<Exception>(() => Connect(expired));
    }

    [SkippableFact]
    public async Task A_valid_token_without_a_profile_can_connect_but_not_join()
    {
        Skip.If(db.SkipReason is not null, db.SkipReason);
        var roomId = await OpenPublicRoom();
        await using var conn = await Connect(db.Tokens.Create(Guid.NewGuid(), null));
        var ex = await Assert.ThrowsAsync<HubException>(() => conn.InvokeAsync<JsonElement>("JoinRoom", roomId));
        Assert.Equal("profile_required", HubCode(ex));
    }
}
