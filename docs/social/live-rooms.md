# Live match rooms: how the app connects

For Max and Funi (app). Fans chat in a room during a match while a live feed posts what happens: goals, cards,
VAR, half-time, full time. The feed comes from the database (`football.match_events`, written by touchline-sync),
so it's only as fresh as the sync's data.

## Rooms

- **Public room:** one per fixture, created on first use. `GET /api/v1/social/fixtures/{fixtureId}/rooms` returns
  it first, followed by the signed-in fan's private rooms for that fixture.
- **Private watch-party rooms:** `POST /api/v1/social/fixtures/{fixtureId}/rooms {"name": "Res watch party"}`
  creates one (max 3 per fan per fixture) with an 8-character `inviteCode` (no I, O, 0 or 1). Share the code;
  friends join with `POST /api/v1/social/rooms/join {"code": "ABCD2345"}` (case, spaces and dashes don't matter).
  Only members see a private room's code and history.
- **When chat is open:** from 3 hours before kickoff to 5 hours after it. `phase` is `not_open`, `open` or
  `closed`; `opensAt` and `closesAt` give the times (UTC). Outside the window the room is read-only.

A room (`RoomView`):

```json
{
  "id": 12, "fixtureId": 345, "kind": "private", "name": "Res watch party",
  "isOwner": true, "isMember": true, "inviteCode": "ABCD2345",
  "phase": "open", "kickoff": "2026-11-28T15:30:00Z", "opensAt": "2026-11-28T12:30:00Z", "closesAt": "2026-11-28T20:30:00Z",
  "homeTeam": "Kaizer Chiefs", "awayTeam": "Orlando Pirates",
  "score": { "home": 1, "away": 0, "stateId": 22 },
  "isHidden": false
}
```

## Connecting to the hub

The hub is at `/hubs/live` (SignalR). Send the Supabase access token as the `access_token` query parameter,
because WebSockets can't carry an `Authorization` header. The official SignalR clients do this for you through
`accessTokenFactory`:

```js
import { HubConnectionBuilder, LogLevel } from "@microsoft/signalr";

const connection = new HubConnectionBuilder()
  .withUrl(`${API_BASE}/hubs/live`, { accessTokenFactory: () => supabase.auth.getSession().then(s => s.data.session.access_token) })
  .withAutomaticReconnect()
  .configureLogging(LogLevel.Warning)
  .build();

connection.on("message", m => addMessage(m));
connection.on("reaction", r => burst(r.key));
connection.on("feed", f => { addFeedLine(f.item); setScore(f.score); });
connection.on("message_hidden", h => removeMessage(h.messageId));
connection.on("room_hidden", r => leaveRoomScreen(r.roomId));

await connection.start();
const { room, messages, feed } = await connection.invoke("JoinRoom", roomId);
```

The token is checked when the connection opens, and **the server closes the connection when the token expires**.
`withAutomaticReconnect` then reconnects with a fresh token from `accessTokenFactory`. The server also closes the
connections of an account that has been suspended or deleted (checked every minute). **After a reconnect, call
`JoinRoom` again** (groups don't survive a new connection). Its result gives you the latest messages and the
whole feed, so you can fill any gap.

A connection with no token, an expired token or an invalid one is refused. A valid token for a fan without a
Touchline profile can connect, but every call fails with `profile_required` (open the app's sign-in flow, which
calls touchline-api's `GET /api/v1/me`).

## Hub methods

| Method | Arguments | Returns | Notes |
|---|---|---|---|
| `JoinRoom` | `roomId` | `{ room, messages, feed }` | Checks access (public, or a member of the private room) and subscribes this connection. `messages` are the latest 50, newest first; `feed` is everything so far, oldest first. Refused for a hidden room (`room_hidden`). 10 joins per 10 seconds per fan. |
| `SendMessage` | `roomId, body` | the `MessageView` | Max 500 characters; cleaned and word-filtered; signed. Only while `phase` is `open`. 5 messages per 10 seconds per fan. Everyone in the room, the sender included, also gets it as `message`. |
| `React` | `roomId, key` | nothing | `key` is one of `fire`, `goal`, `clap`, `shock`, `laugh`, `angry`, `sad`, `var`, `red_card`, `save` (map them to emoji in the app). One per second per fan. Not stored. |
| `LeaveRoom` | `roomId` | nothing | Stops this connection getting the room's events. |

Errors come back as a `HubException`. SignalR wraps its message, so the client sees
`"An unexpected error occurred invoking 'SendMessage' on the server. HubException: room_closed: Chat for this match has closed..."`.
The code is the word after `HubException: ` (for example `/HubException: (\w+):/`). The codes are the same as the REST API's.

**Language, link and mute refusals** (`blocked_content`, `keep_it_clean`, `keep_it_clean_cooldown`, `muted`,
`link_not_allowed`) put a JSON object after `HubException: ` instead, the same body REST returns:
`HubException: {"code":"keep_it_clean","title":"Keep it clean","message":"...","strike":false,"mutedUntil":null}`.
Parse it with `/HubException: (\{.*\})$/s` and show it as [api/errors.md](../api/errors.md) describes (a modal for
`blocked_content` and `muted`). `React` is refused with `muted` too while the fan is muted.

The other codes:

| Code | Meaning |
|---|---|
| `room_not_found` | No such room |
| `not_a_member` | A private room you haven't joined |
| `room_closed` | Chat isn't open (too early, or after the match): read-only |
| `room_hidden` | A moderator closed the room |
| `invalid_text` / `blocked_content` | Empty or too long, or contains a blocked term |
| `invalid_reaction` | Not one of the reaction keys |
| `rate_limited` | Too fast; wait a moment |
| `profile_required`, `account_suspended`, `account_deleted` | The fan's account can't post |

## Events

| Event | Payload |
|---|---|
| `message` | `MessageView`: `{ id, roomId, body, author: { userId, username }, createdAt, isHidden, integrity: { contentHash, keyId, ledgerSeq }, verified }` (`verified` is null until the background verifier has checked it) |
| `reaction` | `{ roomId, key, userId, at }` |
| `feed` | `{ roomId, item: FeedItemView, score: { home, away, stateId } }` |
| `message_hidden` | `{ roomId, messageId }`: a moderator hid a message. Remove it, or replace it with "message removed". |
| `room_hidden` | `{ roomId }`: a moderator closed the room. The connection has been taken out of it; leave the room screen. Its history now reads as placeholders. |

A feed line (`FeedItemView`):

```json
{ "id": 901, "fixtureId": 345, "kind": "goal", "minute": 45, "extraMinute": 2, "teamId": 7,
  "text": "GOAL! Ashley Du Preez scores for Kaizer Chiefs (45+2')", "homeScore": 1, "awayScore": 0, "createdAt": "..." }
```

`kind` is one of: `goal`, `own_goal`, `penalty_goal`, `penalty_missed`, `yellow_card`, `red_card`, `second_yellow`,
`substitution`, `var`, `rescinded` (a VAR-overturned event: "Overturned: ..."), and the phases `kickoff`,
`half_time`, `second_half`, `extra_time`, `penalties`, `full_time`, `postponed`, `suspended`, `cancelled`,
`abandoned`, `interrupted`. Show `text` as is, or use `kind` for an icon.

## Without WebSockets (REST)

| Route | What |
|---|---|
| `GET /api/v1/social/rooms/{id}` | The room |
| `GET /api/v1/social/rooms/{id}/messages?before={id}` | History, newest first, 50 at a time; page back with the oldest id you have |
| `POST /api/v1/social/rooms/{id}/messages {"body": "..."}` | Same as `SendMessage` (201 with the message) |
| `GET /api/v1/social/rooms/{id}/feed` | The feed so far, oldest first |

## Operations note

SignalR groups live inside one server process. Until a backplane (e.g. Redis) is added, **run one instance** of
touchline-api while `Social__Enabled` is true; with two, fans on different instances wouldn't see each other's messages
live (they'd still be saved and appear in history). See [deployment.md](../api/deployment.md).
