# Testing the social module on your machine

This gets you from a fresh clone to:
- the test suite passing
- the API running against a local database, so you can try threads, Calls and live rooms

Everything here is local and throwaway:
- The database runs in Docker on `127.0.0.1` only.
- Passwords, token secrets and signing keys are generated on your machine into `.env`, which is gitignored.

Never commit `.env`. Never paste its contents anywhere. Never point these scripts at a real database.

To play a whole match through Fan Zone on the web app and a phone without signing in (test fans, the match simulator
and the apps' development-only fan switcher), see [LOCAL_TESTING.md](LOCAL_TESTING.md).

Run the commands from the repo root. On Windows, use **Git Bash**: the scripts are bash and use `openssl`, which Git Bash includes.

## 1. Prerequisites

- **.NET 10 SDK.** `dotnet --version` should print 10.x.
- **Docker Desktop**, running, for the local database and the Testcontainers tests. `docker version` should show a Server section.
  Without Docker, the tests can use any throwaway PostgreSQL 15+ server instead (`TOUCHLINE_TEST_PG`, below).
- The pinned Touchline schema (football and app) is in this repo: `tests/db/flyway`.

## 2. Run the tests

The social tests are part of the API's suite (`tests/Touchline.Api.Tests/Social`), so one command runs everything: the
existing API tests, the social unit, API, Postgres and hub tests, the social module on/off switch tests, and the social
SQL behaviour checks (`Db/SocialSchemaTests`: migrations 017–020 applied and rerun, then
`tests/db/social/social_schema_test.sql` as `social_api_user`):

```bash
dotnet test Touchline.sln
```

- With Docker running, the Postgres tests start one throwaway container (Testcontainers).
- Without Docker, point them at any throwaway PostgreSQL 15+ server you run yourself (databases and roles are created on
  it, so never a shared one): `export TOUCHLINE_TEST_PG="Host=127.0.0.1;Port=5432;Username=postgres;Password=…;Database=postgres"`.
- With neither, the Postgres and hub tests are skipped. To make that a failure instead, as CI does, set
  `export TOUCHLINE_REQUIRE_DB_TESTS=true`.
- Only the social tests: `dotnet test Touchline.sln --filter "FullyQualifiedName~Social"`.

## 3. Make your local `.env`

```bash
scripts/social/local-env.sh
```

This writes `.env` for running the whole API locally with the social module on. It refuses to touch an existing `.env`
(which may hold your normal `ConnectionStrings__Touchline`); `--force` first copies it to `.env.bak-<time>` (gitignored).

| Setting | Local value |
|---|---|
| `ConnectionStrings__Touchline` | `app_api_user` on `127.0.0.1:55432`, with a random local password |
| `ConnectionStrings__Social` | `social_api_user` on the same local database, with its own random local password |
| `Social__Enabled` | `true` |
| `Supabase__Url` and `Supabase__JwtSecret` | A random local token secret, so `scripts/social/local-token.sh` can make sign-in tokens for the seeded fans (there's no Supabase locally) |
| `Social__Integrity__*` | New signing, encryption and lookup keys from `tools/Touchline.Social.KeyGen` |

To do it by hand instead:
1. Copy `.env.example` to `.env`.
2. Run `dotnet run --project tools/Touchline.Social.KeyGen`.
3. Paste its `Social__Integrity__…` lines into `.env`.
4. Set `Social__Enabled=true`, both connection strings, `Supabase__Url` and `Supabase__JwtSecret` as in the table.

After `--force`, run `scripts/social/local-db.sh reset` so the database gets the new passwords.

## 4. Start the local database

```bash
scripts/social/local-db.sh up
```

This does five things:
1. Starts Postgres 16 in a container called `touchline-social-local` on `127.0.0.1:55432`.
2. Applies the pinned schema (`tests/db/flyway`).
3. Applies the pending `docs/migrations` files: the API's, then the social 017–020.
4. Gives `app_api_user` and `social_api_user` the passwords from your `.env`.
5. Loads `scripts/social/local-seed.sql`.

The seed data:

| What | Ids |
|---|---|
| Fixture kicking off in 2 hours: Calls open, room chat open | `7001` |
| Live fixture, 1-0, with a goal and a yellow card in the feed | `7002` |
| Finished yesterday, 2-1 | `7003` |
| Kicks off tomorrow | `7004` |
| Teams / players | `7001`–`7004` / `7001`–`7002` |
| Fans | `alice` (moderator), `bongani`, `chidi`; for Fan Zone testing `ModMpho` (moderator), `FanThabo`, `NewLerato` (account under 24 hours) and `PickFan01`–`12` ([LOCAL_TESTING.md](LOCAL_TESTING.md)) |

Other commands:

| Command | What it does |
|---|---|
| `scripts/social/local-db.sh seed` | Moves the matches back to "now" |
| `scripts/social/local-db.sh finish 7001 2 1` | Ends a match, as touchline-sync would |
| `scripts/social/local-db.sh psql` | Opens a SQL shell |
| `scripts/social/local-db.sh reset` | Rebuilds the database from scratch |
| `scripts/social/local-db.sh down` | Deletes the container and its data |

## 5. Run the API

```bash
dotnet run --project src/Touchline.Api --launch-profile http
```

It listens on http://localhost:5147 in Development and reads `.env`. The startup log says `Social module enabled`. Open the
API description at http://localhost:5147/openapi/v1.json (with the social routes, because the module is on), or the
Scalar UI at http://localhost:5147/scalar.

At the first signed-in request, the API logs one `Could not fetch Supabase JWKS` error. That's expected locally: there's no Supabase, and tokens are checked with the local secret instead.

Get a token for a seeded fan; tokens last 60 minutes:

```bash
ALICE=$(scripts/social/local-token.sh alice)
BONGANI=$(scripts/social/local-token.sh bongani)
CHIDI=$(scripts/social/local-token.sh chidi)
API=http://localhost:5147/api/v1/social
```

## 6. What to try

**Health:**

```bash
curl -s $API/health          # status, database, live feed, integrity verifier
curl -s $API/integrity/keys  # the public signing key from your .env
```

**A thread:**

```bash
curl -s -X POST $API/threads -H "Authorization: Bearer $BONGANI" -H 'Content-Type: application/json' \
  -d '{"title":"Harbour v Lions","body":"Who starts up front tonight?"}'
# note the thread id, then reply as chidi:
curl -s -X POST $API/threads/<threadId>/posts -H "Authorization: Bearer $CHIDI" -H 'Content-Type: application/json' \
  -d '{"body":"Nkosi, surely."}'
curl -s "$API/threads/<threadId>/posts"        # anonymous read; each post has "verified" (null until the verifier runs)
curl -s $API/fixtures/7001/thread -H "Authorization: Bearer $BONGANI"   # the match thread (opened on first signed-in visit)
```

**A Call, from making it to the leaderboard:**

```bash
curl -s -X POST $API/calls -H "Authorization: Bearer $BONGANI" -H 'Content-Type: application/json' \
  -d '{"fixtureId":7001,"template":"match_result","params":{"pick":"home"},"confidence":80,"reasoning":"Harbour at home."}'
curl -s -X PUT $API/calls/<callId>/vote -H "Authorization: Bearer $CHIDI" -H 'Content-Type: application/json' \
  -d '{"side":"disagree"}'
scripts/social/local-db.sh finish 7001 2 1            # full time, home win
curl -s -X POST $API/admin/resolve-now -H "Authorization: Bearer $ALICE"   # or wait for the worker (5 minutes)
curl -s $API/calls/<callId>                    # status won, points 16.00 (10 x (1 + 1.0 disagree share) x 0.80)
curl -s $API/leaderboard
```

**A live room:**

```bash
curl -s $API/fixtures/7002/rooms -H "Authorization: Bearer $BONGANI"   # the public room for the live match
curl -s -X POST $API/rooms/<roomId>/messages -H "Authorization: Bearer $BONGANI" -H 'Content-Type: application/json' \
  -d '{"body":"What a goal from Nkosi!"}'
curl -s $API/rooms/<roomId>/messages
curl -s $API/rooms/<roomId>/feed               # the goal and the card from football.match_events
```

For real-time updates, connect a SignalR client to `http://localhost:5147/hubs/live?access_token=<token>` and call `JoinRoom(<roomId>)`; [live-rooms.md](live-rooms.md) has the events. To see the feed update live, add an event in `scripts/social/local-db.sh psql`, for example a second goal: `INSERT INTO football.match_events (sportmonks_event_id, fixture_id, team_id, player_name, type_id, minute, result) VALUES (9700099, 7002, 7003, 'Thabo Nkosi', 14, 55, '2-0');`

**Moderation and integrity:**

```bash
curl -s -X POST $API/mod/post/<postId>/hide -H "Authorization: Bearer $ALICE" -H 'Content-Type: application/json' \
  -d '{"reason":"Testing moderation"}'
curl -s "$API/integrity/records/post/<postId>"   # hashes, ledger position and the signature check
curl -s "$API/integrity/chains/threads/verify"
```

**Errors worth seeing:**
- `scripts/social/local-token.sh newfan` gives a token for someone with no Touchline profile: 403 `profile_required`.
- A vote on your own Call: 400 `own_call`.
- A Call on fixture `7002` (already kicked off): 409 `call_locked`.

Every error code is in [errors.md](../api/errors.md#social-module-apiv1social-off-by-default), and every route in [endpoints.md](endpoints.md).

## 7. Language and links

The language and link policy (what's refused, softened or muted) comes from the team's term sheet, loaded into
`social.language_terms` and `social.link_rules`.
- **Never** commit the sheet, paste its terms anywhere, or put them in tests. `.gitignore` covers `*.xlsx`,
  `language_terms*.csv` and `Touchline_Language_Terms*`.
- Everything in this section is local only.

**1. Download the sheet.** Open the shared sheet and choose File > Download > Microsoft Excel (.xlsx). Leave it in your
Downloads folder: the import picks the newest `.xlsx` whose name contains "Language Terms".

**2. Load it into the local database:**

```bash
scripts/social/local-db.sh import --dry-run        # counts only, writes nothing
scripts/social/local-db.sh import                  # replaces both tables in one transaction
scripts/social/local-db.sh import ~/Downloads/other.xlsx
scripts/social/local-db.sh import --csv terms.csv links.csv   # or the two tabs saved as CSV
```

It prints counts only: terms loaded per list, links loaded, and rows skipped per reason with their sheet row numbers.
It never prints a term.
- **Terms that load:** only rows with status `Approved` and list `hate`, `swear` or `soften`.
- **Links that load:** only `Approved` rows; placeholders and built-in rules (a domain starting with `(`) are skipped.

The API reloads the lists every 5 minutes. To pick them up at once, restart the API, or set
`Social__Moderation__TermRefreshSeconds=10` in `.env` while testing.

**3. Try each refusal.** So nobody has to type real terms, add placeholder words next to the imported ones
(`scripts/social/local-db.sh psql`):

```sql
INSERT INTO social.language_terms (term, list, replacement) VALUES
    ('zzslurtest', 'hate', NULL), ('zzsweartest', 'swear', NULL), ('zzheck', 'soften', 'zzgosh');
```

Then, with the tokens from step 5:

```bash
T=<threadId>   # any thread
# Soften: saved (and signed) with the replacement word
curl -s -X POST $API/threads/$T/posts -H "Authorization: Bearer $BONGANI" -H 'Content-Type: application/json' -d '{"body":"Zzheck what a goal"}'
# keep_it_clean (400, no strike); the 5th within an hour is keep_it_clean_cooldown with mutedUntil 15 minutes ahead
for i in 1 2 3 4 5; do curl -s -X POST $API/threads/$T/posts -H "Authorization: Bearer $BONGANI" -H 'Content-Type: application/json' -d '{"body":"zzsweartest"}'; echo; done
# link_not_allowed (400, no strike), unless the domain is an approved allow rule in the sheet
curl -s -X POST $API/threads/$T/posts -H "Authorization: Bearer $CHIDI" -H 'Content-Type: application/json' -d '{"body":"see unknownsite.com"}'
# blocked_content (400, strike: a signed 24-hour automatic mute), then muted (403) for any write except reports
curl -s -X POST $API/threads/$T/posts -H "Authorization: Bearer $CHIDI" -H 'Content-Type: application/json' -d '{"body":"zzslurtest"}'
curl -s -X POST $API/threads/$T/posts -H "Authorization: Bearer $CHIDI" -H 'Content-Type: application/json' -d '{"body":"clean now"}'
curl -s "$API/integrity/chains/mod/verify"   # the automatic mute is a signed action in the "mod" chain
```

The hub refuses chat messages the same way (the error message is the same JSON; see [live-rooms.md](live-rooms.md)).

**To undo a test mute or cooldown locally,** rebuild the database: `scripts/social/local-db.sh reset`.
Mutes are signed and append-only, so they can't be deleted.

## Notes

- **Values you can't change locally.** `Social__BasePoints` must stay 10 and `Social__EditWindowMinutes` must stay 15. Migration 019 writes these values into the database triggers, so the API refuses to start with any other value.
- **Fake data.** The seed plays the part of touchline-sync (football data) and of a signed-in fan's first `GET /api/v1/me` (fan profiles). Real fans and fixtures only come from those in a shared environment.
- **Social off.** Remove `Social__Enabled` (or set it to `false`) and restart: the social routes and `/hubs/live` are gone (404) and the rest of the API works as usual.
- **Stopping.** Press Ctrl+C to stop the API. `scripts/social/local-db.sh down` removes the database.
