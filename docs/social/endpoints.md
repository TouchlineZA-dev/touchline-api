# Social module endpoints (v1)

Every route, who can call it, and the error codes it can return. All routes are under `/api/v1/social`; the
machine-readable contract is [openapi-v1-social.json](../api/openapi-v1-social.json) (a test fails when it drifts from the code), and
every code is explained in [errors.md](../api/errors.md). The live room hub (`/hubs/live`, SignalR) is described in
[live-rooms.md](live-rooms.md).

**Auth column:** *public* = no token needed (a token, if sent, personalises the answer: `upvotedByMe`, `myVote`,
private rooms). *fan* = a Supabase access token **and** an `app.users` profile (created by touchline-api's
`GET /api/v1/me`); without a profile every fan route answers 403 `profile_required`. *moderator* = a fan who is an
admin (`app.users.is_admin`) or listed in `social.moderators`.

Every route is rate-limited: 600 requests a minute per signed-in user, 300 a minute per IP for everyone else
(429 `rate_limited`). Every route can also answer 400 `invalid_request` (a body or query it can't read), 413 `request_too_large`,
503 `database_unavailable`, and, for fan and moderator routes, 401 `token_missing` / `token_expired` /
`token_invalid` and 403 `profile_required` / `account_suspended` / `account_deleted`. These aren't repeated below.

## Health and identity

| Route | Auth | Returns | Errors |
|---|---|---|---|
| `GET /api/v1/social/health/live` | public | 200 `{status: ok}` while the process is up (no database call) | |
| `GET /api/v1/social/health` | public | 200 ok / 503 unavailable; `database`, `liveFeed` (last pass, lag), `integrity` (`integrityFailures`) | |
| `GET /api/v1/social/me` | fan | `{userId, username, isModerator}` | |

## Threads and posts

| Route | Auth | Returns | Errors |
|---|---|---|---|
| `GET /api/v1/social/threads` | public | Threads, newest activity first. `?kind=match\|team\|player\|open&teamId=&playerId=&page=&pageSize=` | |
| `POST /api/v1/social/threads` | fan | 201 `{thread, firstPost}` from `{title, body}`. 3 per 10 minutes | `invalid_text`, `blocked_content`, `rate_limited` |
| `GET /api/v1/social/threads/{id}` | public | The thread (a placeholder if hidden) | `thread_not_found` |
| `GET /api/v1/social/fixtures/{fixtureId}/thread` | public | The match thread ("Home v Away"). A signed-in visit opens it on first use; anonymous visits only read it | `fixture_not_found`, `thread_not_found` (not opened yet, anonymous) |
| `GET /api/v1/social/teams/{teamId}/thread` | public | The team's thread, opened like the match thread | `team_not_found`, `thread_not_found` |
| `GET /api/v1/social/players/{playerId}/thread` | public | The player's thread, opened like the match thread | `player_not_found`, `thread_not_found` |
| `GET /api/v1/social/threads/{id}/posts` | public | Top-level posts with `replyCount`; Calls attached. `?sort=new\|top&page=&pageSize=` | `thread_not_found` |
| `POST /api/v1/social/threads/{threadId}/posts` | fan | 201 post from `{body, parentId?}` (replies are one level deep). 10 per minute | `thread_not_found`, `thread_hidden`, `invalid_parent`, `post_hidden`, `invalid_text`, `blocked_content`, `rate_limited` |
| `GET /api/v1/social/posts/{id}` | public | One post | `post_not_found` |
| `PATCH /api/v1/social/posts/{id}` | fan | Edit your take `{body}` within 15 minutes; saved as a signed revision | `post_not_found`, `not_author`, `not_editable`, `post_hidden`, `edit_window_closed`, `invalid_text`, `blocked_content`, `rate_limited` |
| `GET /api/v1/social/posts/{id}/replies` | public | Replies, oldest first. `?page=` | `post_not_found` |
| `GET /api/v1/social/posts/{id}/revisions` | public | The original (revision 0) and every edit | `post_not_found` |
| `PUT /api/v1/social/posts/{id}/vote` | fan | `{up: true\|false}` upvote or withdraw. 60 per minute | `post_not_found`, `post_hidden`, `not_votable`, `rate_limited` |

Each post has `author {userId, username}`, `createdAt`, `editedAt`, `revisionCount`,
`integrity {contentHash, keyId, ledgerSeq}` for verification, and `verified` (true once the background verifier has
checked it, false if it failed and was hidden, null before it's been checked). A post in a hidden thread is a
placeholder like a hidden post (`isHidden`, no body, no author) for everyone but moderators.

## Live match rooms

| Route | Auth | Returns | Errors |
|---|---|---|---|
| `GET /api/v1/social/fixtures/{fixtureId}/rooms` | public | The public room (a signed-in visit creates it on first use) and my private rooms | `fixture_not_found` |
| `POST /api/v1/social/fixtures/{fixtureId}/rooms` | fan | 201 private room `{name}` with an invite code; 3 per fan per fixture | `fixture_not_found`, `room_limit_reached`, `invalid_text`, `blocked_content`, `rate_limited` |
| `POST /api/v1/social/rooms/join` | fan | Join with `{code}` | `room_not_found`, `room_hidden`, `rate_limited` |
| `GET /api/v1/social/rooms/{id}` | public | The room | `room_not_found`, `not_a_member` |
| `GET /api/v1/social/rooms/{id}/messages` | public | History, newest first, 50 at a time. `?before={id}` | `room_not_found`, `not_a_member` |
| `POST /api/v1/social/rooms/{id}/messages` | fan | 201 message `{body}` (same as the hub's SendMessage). 5 per 10 seconds | `room_not_found`, `not_a_member`, `room_closed`, `room_hidden`, `invalid_text`, `blocked_content`, `rate_limited` |
| `GET /api/v1/social/rooms/{id}/feed` | public | The match feed so far, oldest first | `room_not_found`, `not_a_member` |

## Calls

| Route | Auth | Returns | Errors |
|---|---|---|---|
| `GET /api/v1/social/calls/templates` | public | The four templates and their allowed values | |
| `POST /api/v1/social/calls` | fan | 201 Call from `{fixtureId, template, params, confidence, reasoning?}`. 10 per hour | `invalid_call`, `invalid_text`, `blocked_content`, `fixture_not_found`, `no_kickoff_time`, `call_locked`, `call_exists`, `rate_limited` |
| `GET /api/v1/social/calls/{id}` | public | The Call with agree/disagree counts, my vote, status and points (resolved only with a signed resolution), `lateVotes` and `invalidVotes` left out at resolution, `verified` | `call_not_found` |
| `PUT /api/v1/social/calls/{id}/vote` | fan | `{side: agree\|disagree}` once, before kickoff | `call_not_found`, `own_call`, `call_locked`, `already_voted`, `post_hidden`, `rate_limited` |
| `GET /api/v1/social/fixtures/{fixtureId}/calls` | public | A fixture's Calls. `?sort=new\|contrarian&page=&pageSize=` | |
| `GET /api/v1/social/users/{userId}/calls` | public | A fan's Calls. `?status=open\|won\|lost\|void&page=&pageSize=` | |

## Leaderboard and reputation

| Route | Auth | Returns | Errors |
|---|---|---|---|
| `GET /api/v1/social/leaderboard` | public | Rows `{rank, userId, username, score, won, lost, void, accuracy, tier}`. `?period=season\|week&clubId=&page=&pageSize=` | `schema_not_ready` (clubId before `favourite_club_id` is live) |
| `GET /api/v1/social/users/{userId}/reputation` | public | Season, week and all-time records with tier and accuracy | `user_not_found` |
| `GET /api/v1/social/me/reputation` | fan | My reputation | |

## Moderation and reports

| Route | Auth | Returns | Errors |
|---|---|---|---|
| `POST /api/v1/social/reports` | fan | 201 from `{targetType: thread\|post\|room_message\|room, targetId, reason, note?}`. 20 per hour. Allowed while muted (the note still goes through the language policy) | `invalid_target`, `invalid_request`, `invalid_text`, `target_not_found`, `already_reported`, `rate_limited` |
| `POST /api/v1/social/mod/{targetType}/{id}/hide` | moderator | Hide with `{reason}`; a signed mod action. Hidden room messages are removed live | `not_moderator`, `invalid_target`, `target_not_found`, `no_change`, `invalid_text` |
| `POST /api/v1/social/mod/{targetType}/{id}/unhide` | moderator | Unhide with `{reason}` | `not_moderator`, `invalid_target`, `target_not_found`, `no_change`, `invalid_text` |
| `GET /api/v1/social/mod/actions` | moderator | The moderation log, newest first. `?page=&pageSize=` | `not_moderator` |
| `GET /api/v1/social/mod/reports` | moderator | The queue: target, reason, decrypted note, reports per target. `?status=open\|actioned\|dismissed\|all&reveal=true&page=` (reveal is logged) | `not_moderator`, `schema_not_ready` (reveal before migration 018) |
| `POST /api/v1/social/mod/reports/{id}/resolve` | moderator | `{action: hide\|dismiss, reason}` | `not_moderator`, `report_not_found`, `report_resolved`, `invalid_request`, `invalid_text` |
| `POST /api/v1/social/admin/resolve-now` | moderator | Run one Call resolution pass: `{checked, resolved, pending, integrityFailures}` | `not_moderator` |
| `POST /api/v1/social/admin/checkpoints` | moderator | 201: make a signed checkpoint now | `not_moderator` |

## Integrity (public verification)

| Route | Auth | Returns | Errors |
|---|---|---|---|
| `GET /api/v1/social/integrity/keys` | public | Public signing keys `{id, alg: ES256, crv: P-256, spki, x, y, active}` | |
| `GET /api/v1/social/integrity/records/{type}/{id}` | public (a private room's messages: members and moderators) | `type`: thread, post, post_revision, call, call_vote, room_message, mod_action, call_resolution. Hashes, ledger seq, key id, signature and each check. 10 per minute per caller | `invalid_record_type`, `record_not_found`, `not_a_member`, `rate_limited` |
| `GET /api/v1/social/integrity/chains/{chain}/verify` | public (a private room's chain: members and moderators) | Walk a chain (`threads`, `mod`, `thread:{id}`, `room:{id}`). `?fromSeq=&limit=` (max 5000); continue from `nextFromSeq`. 10 per minute per caller, and 2 walks at once service-wide | `invalid_chain`, `chain_not_found`, `not_a_member`, `rate_limited` |
| `GET /api/v1/social/integrity/checkpoints/latest` | public | The newest signed checkpoint (with `rootMatches`, `signatureValid`) | `checkpoint_not_found` |
| `GET /api/v1/social/integrity/checkpoints` | public | Checkpoints, newest first. `?page=&pageSize=` | |
