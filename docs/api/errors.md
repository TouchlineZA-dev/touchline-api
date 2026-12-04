# Error responses

**Format:** every error is an RFC 9110 problem-details body (`application/problem+json`):

```json
{ "type": "...", "title": "Prices changed", "status": 409, "detail": "Prices changed since this quote, so nothing was saved.",
  "code": "price_changed", "current": { ...new quote or current state... } }
```

**Status codes:** the existing statuses are unchanged:
- 400: validation;
- 401: not signed in or bad token;
- 403: not allowed;
- 404: missing (e.g. no team yet);
- 409: conflict;
- 503: data or schema not available.

**`code`:** machine-readable, so the app never parses English. It's present on every fantasy and account error. Rule violations also list every broken rule in `errors`.

## Codes

| Status | `code` | Meaning | What the app does |
|---|---|---|---|
| 400 | `rule_violation` | One or more fantasy rules are broken; `errors` lists them | Show the errors |
| 400 | `insufficient_funds` | The transfers cost more than the bank holds | Show the shortfall; suggest cheaper players |
| 400 | `target_gameweek_required` | A squad, lineup, transfer or chip write didn't say which gameweek it's for | Send `gameweekId` from `GET /fantasy/team/squad` or `/snapshot` |
| 400 | `idempotency_key_required` | A transfer confirmation came without an `Idempotency-Key` header | Generate a UUID per confirmation and resend |
| 401 | `token_expired` (`retry: "refresh"`) | The access token has expired. `WWW-Authenticate: Bearer error="invalid_token"` | Refresh the Supabase session silently and retry the request once. Keep the form as it is |
| 401 | `token_missing` (`retry: "sign_in"`) | No `Authorization` header | Attach the token; if there is no session, sign in |
| 401 | `token_invalid` (`retry: "sign_in"`) | Wrong project or audience, bad signature, malformed | Sign in again (a refresh can't fix it) |
| 401 | `invalid_subject` | The token has no valid `sub` | Sign in again |
| 403 | `forbidden` | Signed in but not allowed (e.g. not an admin, not a league member) | Hide the action |
| 403 | `account_suspended` | Suspended account: reads only | Show the suspension notice |
| 403 | `account_deleted` | The account was deleted | Sign out |
| 403 | `reauthentication_required` | Export or deletion needs a sign-in within the last 10 minutes | Ask the fan to sign in again, then retry |
| 404 | `not_found` | E.g. no team for this season yet | Offer to create one |
| 409 | `stale_squad` | The team changed since the app loaded it (another device, or the version in the quote). `current` has the latest squad when available | Reload, show the latest team, let the fan redo the change |
| 409 | `gameweek_locked` | The target gameweek's deadline has passed; nothing was saved. `current.nextGameweek` says where changes go now | Move the edit to the next gameweek if the fan wants |
| 409 | `gameweek_window_closed` | The previous gameweek still has unfinished fixtures; changes for the next gameweek are not open yet | Keep the squad read-only and retry when those fixtures finish |
| 409 | `squad_already_picked` | A first squad pick when a squad exists (or another device just saved one) | Load the saved squad |
| 409 | `price_changed` | A price moved between preview and confirmation. `current` is a new quote | Show the new quote and confirm again |
| 409 | `quote_expired` | The quote is older than 15 minutes. `current` is a new quote | Show the new quote and confirm again |
| 409 | `idempotency_key_reused` | This key was already used for a **different** request | Use a new key; the original request's result stands |
| 409 | `username_taken` | Another manager holds the username (never says who) | Ask for another username |
| 409 | `chip_not_cancellable` | Wildcard can't be cancelled, or the chip isn't active that week | Explain |
| 409 | `legacy_email_unlinked`, `email_in_use` | Account email conflicts on first sign-in (see `docs/accounts/policies.md`) | Show the recovery text |
| 503 | (title "Schema not ready") | A migration the feature needs isn't applied yet | Retry later |
| 503 | (title "Sportmonks codes not confirmed") | Scoring decoding isn't enabled | Retry later |
| 400 | `invalid_request` | The body or query couldn't be read (missing field, wrong type, bad JSON). `errors` lists them; `violations` has each `field` | Fix the request (a client bug) |
| 400 | `username_cooldown` | The username was changed less than 30 days ago | Show the date in the message |
| 404 | `draft_not_found` | No draft of that kind (never saved, discarded or expired) | Start the wizard fresh |
| 409 | `team_exists` | This manager already has a team this season | Load the team |
| 409 | `league_full` | The league has 20 teams | Explain; nothing to retry |
| 409 | `already_member` | The team is already in that league | Open the league |
| 409 | `draft_stale` | Another device saved (or discarded) the draft since it was loaded. `current` has the newer draft, or `draft: null` | Ask: keep theirs, or overwrite with mine (save again with `current.version`) |
| 409 | `conflict` | Any other conflict without a more specific code | Reload |
| 413 | `request_too_large` | The body is over 64 KB | Send less (drafts: keep payloads small) |
| 429 | `rate_limited` | Too many requests from this manager in a minute (checked before the token, so it can come first) | Wait and retry. **Never a sign-out** |
| 503 | `drafts_unavailable` | Drafts need migration 015 (touchline-sync V051), not applied yet | Keep the draft on the device; everything else works |
| 400 | `unknown_category` | `GET /news?category=` with an id that isn't in `/news/categories` | Use an id from `/news/categories` |
| 503 | `news_unavailable` | The news feed has never been written (no `sync.news_cache` row). An empty or stale feed is 200 with `status` instead | "News isn't available"; the rest of the app works |

**Which errors mean "sign in again"?** Only 401 with `retry: "sign_in"` (`token_missing`, `token_invalid`), and 403 `account_deleted`. 401 `token_expired` means refresh and retry. Every other status (400, 403, 404, 409, 413, 429, 5xx) is about the request or the data, never the session: show the message, keep what the manager typed, and never sign them out.

## Rule names

Every 400 has `violations`: one `{ "rule", "message" }` per problem, in the same order as `errors`, so a wizard can highlight the right field. Rules that aren't listed below come back as `rule`.

| Area | Rule names |
|---|---|
| Squad | `squad_size`, `duplicate_player`, `unknown_player`, `unknown_position`, `player_unavailable`, `position_count`, `club_limit`, `over_budget` |
| Starting XI and bench | `formation_not_allowed`, `formation_range`, `formation_mismatch`, `starters_count`, `starting_gk`, `bench_count`, `bench_gk`, `bench_gk_swap`, `lineup_changes_players` |
| Captaincy | `captain_missing`, `vice_captain_missing`, `captain_vice_same`, `captain_not_starter`, `vice_captain_not_starter` |
| Transfers | `transfer_empty`, `transfer_count_mismatch`, `transfer_duplicate`, `transfer_not_in_squad`, `transfer_already_in_squad`, `transfer_position_mismatch`, `insufficient_funds` |
| Chips | `chip_unknown`, `chip_used`, `chip_one_per_gameweek` |
| Leagues | `league_code_format`, `league_name_length`, `league_full`, `already_member`, `owner_cannot_leave` |
| Account | `username_length`, `username_characters`, `username_reserved`, `favourite_club_unknown`, `team_name_length` |
| Drafts | `draft_kind`, `draft_payload`, `draft_step`, `draft_version` |
| Unreadable request | `invalid_request` (with `field`) |

## Writes, versions and retries

- **Target gameweek.** Every squad, lineup, transfer and chip write names `gameweekId`. The legacy `gameweek` number is still accepted. Responses carry `gameweek` (id, number, deadline in UTC and SAST, locked), `version` and `serverTimeUtc`. A request for a locked gameweek never edits the next one (`gameweek_locked`).
- **Versions.** `GET /fantasy/team/squad` and `/snapshot` send the squad version as the ETag (`"v{version}-…"`).
  - **Lineup and legacy transfer writes:** send it back in `If-Match`.
  - **Transfer confirmations:** carry the quote's `squadVersion`.
  - **How the check works:** writes to one team are serialised with a row lock, and the version is a concurrency token on the update. Two devices editing the same version: one wins, the other gets `409 stale_squad`.
- **Transfers.**
  1. `POST /fantasy/team/transfers/preview` returns a quote with `gameweekId`, `squadVersion`, `priceRevision`, sale proceeds, purchase cost, bank before and after, free transfers before and after, points hit, `valid` and `violations`, `quotedAtUtc` and `expiresAtUtc`.
  2. `POST /fantasy/team/transfers/confirm` takes the quote's values plus an `Idempotency-Key` header.
  3. Retrying with the same key and body returns the **original receipt** (`replayed: true`), even after a restart or the deadline. That's how a response lost after the commit is recovered.
- **Receipts.** Each accepted confirmation has one receipt, stored in `app.fantasy_receipts`, holding:
  - receipt id;
  - versions before and after;
  - each transfer with its prices;
  - money and hits;
  - the time.

## Social module (`/api/v1/social`, off by default)

These codes come from the social module (threads, Calls, live rooms, moderation; [docs/social/README.md](../social/README.md)),
which only exists when `Social__Enabled` is true. Same problem-details format and stable `code` as above; 400s with several
problems also carry `errors` (a list of messages). Hub errors (`/hubs/live`) use the same codes
([live-rooms.md](../social/live-rooms.md) explains how to read them). Every route and its codes: [social/endpoints.md](../social/endpoints.md).

```json
{ "type": "https://tools.ietf.org/html/rfc9110#section-15.5.10", "title": "Conflict", "status": 409,
  "detail": "This match has kicked off: Calls and votes are locked.", "code": "call_locked" }
```

### Sign-in and accounts

| Code | Status | Meaning | What the app does |
|---|---|---|---|
| `token_missing` | 401 | No `Authorization: Bearer` header (or no `access_token` on the hub) | Sign in |
| `token_expired` | 401 | The Supabase token expired (`retry: refresh`) | Refresh the session and retry once |
| `token_invalid` | 401 | Wrong project, audience or signature, or malformed (`retry: sign_in`) | Sign in again |
| `profile_required` | 403 | Valid token, but no Touchline profile yet | Call touchline-api `GET /api/v1/me`, then retry |
| `account_suspended` | 403 | The account is suspended (or inactive) | Explain; no retry |
| `account_deleted` | 403 | The account was deleted | Sign out |
| `not_moderator` | 403 | A moderator-only route | Hide the action |

### Requests

| Code | Status | Meaning |
|---|---|---|
| `invalid_request` | 400 | A body, query or value the API can't read (missing field, wrong type, unknown `sort`/`status`/`period`, bad `side` or `action`) |
| `invalid_text` | 400 | Text empty after cleaning, or too long (titles 120, posts 4000, messages 500, reasoning 1000, notes and reasons 500) |
| `invalid_call` | 400 | Unknown template, bad or missing parameters, or confidence outside 50-100; `errors` lists each problem |
| `invalid_parent` | 400 | `parentId` isn't a post in this thread |
| `invalid_reaction` | 400 | Not one of the reaction keys (hub) |
| `invalid_target` | 400 | `targetType` isn't thread, post, room_message or room |
| `invalid_record_type` | 400 | Verification `type` isn't a record type |
| `cannot_block_self` | 400 | You can't block yourself (022) |
| `invalid_player` | 400 | That player isn't up for this award (didn't play, or not a Man of the Match winner in the round) (023) |
| `invalid_chain` | 400 | Not a chain name (`threads`, `mod`, `thread:{id}`, `room:{id}`) |
| `own_call` | 400 | You can't vote on your own Call |
| `request_too_large` | 413 | Body over 64 KB |
| `rate_limited` | 429 | Too many requests for this fan; wait (`Retry-After`) and retry |

### Language, links and mutes

Everything a fan types goes through the language and link policy before it's signed or stored: thread titles, post
bodies and edits, Call reasoning, private room names, room chat (REST and the hub), report notes and moderators'
reasons. The checks run in this order across all the request's fields: hate, then links, then swearing, then softening.

**Every refusal here has the same body**, on REST (as problem details) and on the hub (as the error message):

```json
{ "code": "keep_it_clean", "title": "Keep it clean",
  "message": "Touchline is a clean space for every fan. Your post has language we don't allow, so please edit it and try again.",
  "strike": false, "mutedUntil": null }
```

- `mutedUntil` is an ISO-8601 UTC instant (`"2026-12-04T12:05:00Z"`) or `null`.
- REST bodies also carry the usual `type`, `status` and `detail` (the same text as `message`).
- On the hub, the HubException message is this JSON after `HubException: ` (see [live-rooms.md](../social/live-rooms.md)).
- No response, and nothing the fan can see, ever names the matched word, phrase, list or link rule.

| Code | Status | When | Title | Message | `strike` | `mutedUntil` |
|---|---|---|---|---|---|---|
| `blocked_content` | 400 | Hate speech, slurs, threats or harassment; an adult link (.xxx, .porn, .sex, .adult, or a site the sheet blocks as adult) or a hate word or explicit word inside a link | Post not published | Touchline has zero tolerance for hate speech, slurs, threats or harassment. This wasn't posted, and your account is muted for 24 hours. Repeated breaks can lead to a permanent ban. | `true` | when the 24-hour mute ends |
| `keep_it_clean` | 400 | Swearing | Keep it clean | Touchline is a clean space for every fan. Your post has language we don't allow, so please edit it and try again. | `false` | `null` |
| `keep_it_clean_cooldown` | 400 | The 5th swearing refusal within an hour, and anything posted during the 15 minutes after it | Take a breather | You've tried to post blocked language a few times. You can post again in 15 minutes. | `false` | when the cooldown ends |
| `muted` | 403 | Any write while muted: posts, edits, threads, Calls, votes, room names, chat messages, reactions. **Not reports:** a muted fan can still report (team decision; the note still goes through the language policy and the reports rate limit applies) | You're muted | You broke Touchline's community rules, so you can't post or chat until {time}. You can still read and follow matches. ({time} is South African time, e.g. "14:05 on 4 December (SAST)") | `false` | when the mute ends |
| `link_not_allowed` | 400 | A link to a site that isn't on the trusted list (unknown sites, link shorteners, IP addresses, blocked domains) | Link not allowed | Links are only allowed to trusted football and news sites. | `false` | `null` |

**Front end.**
- **`blocked_content` and `muted`:** show the `title` and `message` in a **modal**, not a toast. These mean a strike or a
  mute, and the fan needs to read them.
- **Times:** when `mutedUntil` is present, show it in the fan's local time ("You can post again at 14:05"), and disable
  the composer until then.
- **The other codes:** show the title and message inline next to the composer and **keep what the fan typed**, so they
  can edit it and try again.
- **Softened words:** these aren't refused. The saved post simply has the replacement word, so show the returned body,
  not what was typed.
- **While muted:** reading, following matches, joining rooms and **reporting** still work; every other write gets `muted`.
  Keep the Report action available to a muted fan.

### Not found

| Code | Status | Meaning |
|---|---|---|
| `thread_not_found` | 404 | No such thread, or (anonymous) a fixture/team/player thread nobody signed in has opened yet |
| `post_not_found` | 404 | No such post |
| `call_not_found` | 404 | No such Call |
| `room_not_found` | 404 | No such room, or an invite code that doesn't match a room |
| `fixture_not_found` | 404 | No such fixture in `football.fixtures` |
| `team_not_found` | 404 | No such team |
| `player_not_found` | 404 | No such player |
| `user_not_found` | 404 | No such user |
| `message_not_found` | 404 | No such message in that room (022) |
| `gameweek_not_found` | 404 | No such gameweek (023) |
| `target_not_found` | 404 | The reported or moderated item doesn't exist |
| `report_not_found` | 404 | No such report |
| `record_not_found` | 404 | No such record (or it has no ledger entry) |
| `chain_not_found` | 404 | The chain has no entries from that point |
| `checkpoint_not_found` | 404 | No checkpoint has been made yet |

### Conflicts and state

| Code | Status | Meaning |
|---|---|---|
| `not_author` | 403 | Only the author can edit or remove a post or room message |
| `not_a_member` | 403 | A private room you haven't joined (also for verifying its chain or messages), or leaving one you're not in |
| `not_owner` | 403 | Only a private room's owner can rename it, reset its code or close it (022) |
| `edit_window_closed` | 409 | Posts can be edited for 15 minutes after posting |
| `not_editable` | 409 | A Call's post can never be edited |
| `not_votable` | 409 | Calls take agree/disagree votes, not upvotes |
| `post_hidden` | 409 | The post (or Call) was hidden by a moderator |
| `thread_hidden` | 409 | The thread was hidden by a moderator |
| `thread_race` | 409 | A system thread was created at the same moment; retry (shouldn't happen in practice) |
| `call_locked` | 409 | The match has kicked off: no new Calls or votes |
| `call_exists` | 409 | You already made this kind of Call on this match |
| `already_voted` | 409 | You already voted on this Call (votes can't change) |
| `no_kickoff_time` | 409 | The fixture has no kickoff time yet, so it can't take Calls or picks |
| `room_closed` | 409 | Chat isn't open (too early, or after the match), or the owner closed the private room: read-only |
| `room_hidden` | 409 | A moderator closed the room (also refuses hub JoinRoom) |
| `room_limit_reached` | 409 | At most 3 private rooms per fan per match |
| `already_reported` | 409 | You already reported this item |
| `report_resolved` | 409 | The report was already resolved |
| `no_change` | 409 | Hiding something already hidden, or unhiding something visible |
| `post_removed` | 409 | The author removed this post: it can't be edited, voted on, replied to or removed again (022) |
| `message_removed` | 409 | You already removed this room message (022) |
| `not_removable` | 409 | A Call can't be removed or withdrawn (022) |
| `public_room` | 409 | A match's public room can't be renamed, re-coded, closed or left, and has no member list (022) |
| `owner_cannot_leave` | 409 | The owner can't leave their own room; close it instead (022) |
| `pick_locked` | 409 | Win-prediction picks lock at kickoff (022) |
| `not_halftime` | 409 | The half-time switch window isn't open (before half-time, after the second half starts or the window's time is up) (023) |
| `already_switched` | 409 | You've already switched your pick for this match: once per match (023) |
| `no_prematch_pick` | 409 | Only fans who picked before kickoff can switch (023) |
| `same_pick` | 409 | A switch must change the pick (023) |
| `motm_not_open` | 409 | Man of the Match voting opens at full time (023) |
| `motm_closed` | 409 | Man of the Match voting has closed (023) |
| `motm_unavailable` | 409 | The match has no lineups, so there's no Man of the Match vote (023) |
| `motw_not_open` | 409 | Man of the Weekend voting hasn't opened yet (023) |
| `motw_closed` | 409 | Man of the Weekend voting has closed (023) |
| `motw_unavailable` | 409 | The round has no Man of the Match winners to vote on (023) |

### Availability

| Code | Status | Meaning |
|---|---|---|
| `database_unavailable` | 503 | The database can't be reached right now; retry shortly |
| `schema_not_ready` | 503 | A feature needs a migration that isn't live yet (the club filter needs `app.users.favourite_club_id`; revealing a reporter needs migration 018; resolving Calls, and closing a report on an item that's already hidden, need migration 019; removing, private room management, blocking, replies to me and Match Insight need migration 022; the half-time switch, awards and match stats need migration 023) |
