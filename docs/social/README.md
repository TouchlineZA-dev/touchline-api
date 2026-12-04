# Social module (off by default)

Threads, match Calls, live match rooms, moderation and the language policy for Touchline fans. Moved from
TouchlineZA-dev/social_interactive at v0.2.0 (commit a54dc29) into touchline-api as a module that is **off unless
`Social__Enabled=true`**.

## What it does

| Area | What fans get | More |
|---|---|---|
| Threads and posts | Open, match, team and player threads; one level of replies; 15-minute edit window; upvotes | [endpoints.md](endpoints.md) |
| Calls | Pre-match predictions from templates (match result, total goals, both teams to score, clean sheet), agree/disagree votes until kickoff, resolved after full time into a Call Score and leaderboard | [endpoints.md](endpoints.md) |
| Live rooms | One public room per match plus private invite-code rooms; chat, reactions and a live feed from `football.match_events`, over SignalR at `/hubs/live` | [live-rooms.md](live-rooms.md) |
| Moderation | Reports (stored encrypted), a moderator queue, hide/unhide, all as signed moderator actions | [endpoints.md](endpoints.md) |
| Language and links | Hate (refused, 24-hour mute), swearing (refused, cooldown after repeats), softened words, a link allow-list. Terms come from the team's sheet via the term import, never from code or config | [errors.md](../api/errors.md#language-links-and-mutes) |
| Fan Zone basics (022) | Remove your own takes and room messages (a signed soft-remove: "Removed by the author"), rename/reset/close/leave private rooms, block fans, my posts/replies (with an unseen count)/Calls/rooms, thread search | [endpoints.md](endpoints.md#blocking-and-my-activity-022) |
| Match Insight (022) | Fans' win picks (changeable until kickoff), top predictors weighted by tier, head to head, form, buzz and a simple stats estimate, frozen into a signed snapshot at kickoff, with a public track record. Football stats and fan opinion | [match-insight.md](match-insight.md) |
| Half-time, awards and stats (023) | Switch your pick once at half-time with a reason, Touchline Man of the Match and Man of the Weekend votes, a hall of fame, and a match stats panel. Football stats and fan opinion only | [match-insight.md](match-insight.md#half-time-switch) |
| Integrity | Every published row is hashed, signed (ECDSA P-256) and chained; triggers make content append-only; a background verifier and daily checkpoints | [integrity.md](integrity.md) |

Muted fans can read, follow matches, join rooms **and report**; every other write gets 403 `muted`.

## Switching it on

Off (the default), the API behaves exactly as without the module: no `/api/v1/social/...` routes (404), no `/hubs/live`,
no social background workers and no social database connection. Tests prove this (`tests/Touchline.Api.Tests/Social/SocialSwitchTests.cs`).

To switch it on in an environment:

1. Phatu has applied migrations 017–020 (022 for the Fan Zone basics and Match Insight, 023 for the half-time switch, awards and match stats), set the `social_api_user` password and run the term import (below).
2. Set the configuration below in the host's variables (secrets in the secret store).
3. Set `Social__Enabled=true` and **keep the service at one instance** (SignalR groups live in memory until a backplane is
   added; [deployment.md](../api/deployment.md#social-module-off-by-default)).
4. Check `GET /api/v1/social/health` answers 200 with `database: ok`.

Switching it off again is just `Social__Enabled=false` (or removing it). Nothing is deleted.

## Configuration

Everything is under `Social:` (environment variables `Social__...`), except the connection string. When the module is off
none of it is read. Startup refuses unsafe values outside Development and Testing (`SocialStartupValidation` in
`src/Touchline.Api/Social/SocialOptions.cs`); messages name the setting, never its value.

| Setting | Default | Notes |
|---|---|---|
| `Social__Enabled` | `false` | The switch |
| `ConnectionStrings__Social` | — (required when on) | Its own connection as `social_api_user`, `SSL Mode=Require`. Never `app_api_user`, an owner or the worker. The module never uses `ConnectionStrings__Touchline`, and the main API never uses this one |
| `Social__Integrity__SigningKeys__N__Id`, `__PrivateKeyPem`, `__PublicKeyPem` | throwaway in Development/Testing | ECDSA P-256 signing keys. **Secret** |
| `Social__Integrity__ActiveSigningKeyId` | first key with a private half | |
| `Social__Integrity__EncryptionKeys__N__Id`, `__Key` | throwaway in Development/Testing | AES-256-GCM field-encryption keys (base64, 32 bytes). **Secret** |
| `Social__Integrity__ActiveEncryptionKeyId` | first key | |
| `Social__Integrity__LookupKey` | throwaway in Development/Testing | HMAC-SHA256 key for "already reported" lookups. **Secret; never rotate** |
| `Social__BehindProxy` | `false` | `true` on Railway: per-IP social limits use the client address from X-Forwarded-For (social routes only) |
| `Social__RateLimits__*` | see `SocialRateLimits.cs` | Posts 10/min, threads 3/10 min, votes 60/min, Calls 10/h, reports 20/h, room writes 10/min, 600/min per user and 300/min per IP on social routes. Separate from the API's `RateLimits__*`, which are unchanged |
| `Social__Moderation__TermRefreshSeconds` | 300 | How often the term list is reloaded from the database |
| `Social__LiveFeed__*`, `Social__Resolution__*`, `Social__IntegrityVerifier__*`, `Social__Checkpoint__*`, `Social__HubSessions__*` | on | Background workers (`Enabled`, poll intervals) |
| `Social__PickMinAccountAgeHours` | 24 | A win pick counts publicly only if the account was this old when it was made (the fake-account guard) |
| `Social__InsightCacheSeconds` | 30 | How long a match's insight is cached |
| `Social__Insight__SnapshotEnabled`, `__SnapshotPollSeconds`, `__SnapshotLookbackDays` | true, 60, 3 | The background pass that takes kickoff snapshots |
| `Social__HalftimeWindowMinutes` | 25 | The half-time switch window's limit, from when half-time was first seen |
| `Social__MotmHours` | 24 | Man of the Match voting stays open this long after full time |
| `Social__MotwMaxWaitHours`, `Social__MotwHours` | 72, 48 | Man of the Weekend opens at the latest this long after the round's last full time, and stays open this long |
| `Social__StatsCacheMinutes` | 5 | How long the match stats panel is cached |
| `Social__BasePoints`, `Social__EditWindowMinutes` | 10, 15 | Must stay: migration 019 writes them into database triggers |

Generate keys with `dotnet run --project tools/Touchline.Social.KeyGen` (prints `Social__Integrity__...` lines; paste them
into the password manager and the host, never into the repo). Placeholders are in [.env.example](../../.env.example).
Authentication is the API's own Supabase JWT setup; the hub additionally accepts the token as `?access_token=` (WebSockets
can't send headers).

## Migration order

Pending, for Phatu ([docs/migrations/README.md](../migrations/README.md#social-migrations-017020-pending-for-phatu)):

1. The existing touchline-sync Flyway versions (already live).
2. `017_social_schema.sql`, `018_social_reveal_reporter.sql`, `019_social_hardening.sql`, `020_social_language_terms.sql`,
   in that order, as the next free Flyway versions in touchline-sync, by an owner.
3. `ALTER ROLE social_api_user WITH LOGIN PASSWORD '…'` in the Supabase SQL editor (Phatu only; never in a file).
4. The term import, with the owner role, `--dry-run` first: `scripts/social/import-language-terms.sh` (counts only,
   never terms). Never commit the sheet or any export of it.

The database tests apply them in the same order on a throwaway server: pinned Flyway (`tests/db/flyway`), the API's
pending migrations, then 017–020, plus the social SQL checks (`tests/db/social/social_schema_test.sql`).

## Code layout

| Where | What |
|---|---|
| `src/Touchline.Social.Core` | Rules with no web or database dependencies: integrity, Call templates and resolution, scoring, word filter, link policy |
| `src/Touchline.Api/Social` | The module: `SocialModule.cs` (registration, the switch), `SocialOptions.cs`, `SocialRateLimits.cs`, `SocialOpenApi.cs`, and `Controllers`, `Services`, `Hubs`, `Workers`, `Data`, `Users` |
| `tools/Touchline.Social.TermImport` | The term import (run through `scripts/social/import-language-terms.sh`) |
| `tools/Touchline.Social.KeyGen` | Prints new integrity keys |
| `tests/Touchline.Api.Tests/Social` | The social tests (unit, API, Postgres, hub) and the on/off switch tests |
| `docs/api/openapi-v1-social.json` | The OpenAPI document with the module on (`openapi-v1.json` is the default, off) |

## More

- Every error code: [docs/api/errors.md](../api/errors.md#social-module-apiv1social-off-by-default)
- Every route: [endpoints.md](endpoints.md)
- Live rooms and the hub protocol: [live-rooms.md](live-rooms.md)
- Integrity model and verification: [integrity.md](integrity.md)
- Testing it on your machine: [local-testing.md](local-testing.md)
