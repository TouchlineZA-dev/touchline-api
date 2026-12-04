# Migrations for the API's app schema

These SQL files create and change the `app` tables that touchline-api owns. They are **applied by hand in the Supabase SQL Editor**, by an owner account (postgres), **in number order**. The API's own database role (`app_api_user`) can't run them.

| File | What it does |
|---|---|
| `001_grants_player_prices.sql` | Gives `app_api_user` access to `app.player_prices` and `app.player_price_changes` (fixes `/players`) |
| `002_users_auth_link.sql` | `app.users.auth_user_id`; `password_hash` nullable |
| `003_fantasy_core.sql` | Fantasy tables and columns; budget default 100.0 |
| `004_seed_gameweeks_2026_27.sql` | The 28 gameweeks of the 2026/27 PSL season |
| `005_rls_policies_for_api.sql` | Policies so `app_api_user` can use the 003 tables with row-level security on |
| `006_player_availability_overrides.sql` | Admin overrides for which players can be picked and priced (insert only) |
| `007_gameweek_calendar.sql` | Persisted gameweek numbers and the insert-only fixture→gameweek assignment history (Sprint 1, not applied yet) |
| `008_rules_versions.sql` | Rules and points-table versions on gameweek entries and points results (Sprint 2, not applied yet) |
| `009_accounts.sql` | Optional email, usernames, favourite club, suspension and deletion flags, rename history, notification preferences (Sprint 3, not applied yet) |
| `010_safe_writes.sql` | Receipts with idempotency keys, granted free transfers, the locked deadline snapshot, cancellable chips (Sprint 4, not applied yet) |
| `011_settlement.sql` | Gameweek state machine, fixture resolutions, score revisions and corrections (Sprint 5, not applied yet) |
| `012_admin_audit_log.sql` | Insert-only audit log of every admin route call (Sprint 7, not applied yet) |
| `015_wizard_drafts.sql` | Wizard drafts: save and resume unfinished input per manager (onboarding, squad, lineup, transfers, league). Cleared by UPDATE, never deleted (audit 25 Nov 2026, not applied yet) |
| `016_advertising_platform.sql` | Soccer-product advertisers, ad placements, campaigns, creatives and anonymous event tracking (not applied yet) |
| `017_social_schema.sql` | Social module: the `social` schema, the `social_api_user` role (no password), its grants, RLS and the append-only triggers (**pending**) |
| `018_social_reveal_reporter.sql` | Social module: the signed `reveal_reporter` moderator action (**pending**) |
| `019_social_hardening.sql` | Social module: hardening after the 2026-11-28 review (lock rules, signed Call resolutions, verifier tables) (**pending**) |
| `020_social_language_terms.sql` | Social module: language terms, link rules and language events (**pending**; the term import runs after it) |
| `021_player_valuation_engine.sql` | Fantasy: the player valuation engine and locked prices |
| `022_social_fan_zone.sql` | Social module, Fan Zone: author removals, private room management, blocks, reply markers, match picks and kickoff snapshots (**pending**, after 021) |
| `023_social_halftime_awards.sql` | Social module: half-time switch and snapshots, Man of the Match, Man of the Weekend; read grants on lineups, match events and gameweeks (**pending**, after 022) |

touchline-sync keeps the same SQL as Flyway versions, so a Flyway run there is a no-op for anything already applied here:

| Here | touchline-sync |
|---|---|
| 001 | V034 |
| 002 | V033 |
| 003 | V035 |
| 004 | V036 |
| 005 | V037 |
| 006 | V038 |
| 007 | V043 |
| 008 | V044 |
| 009 | V045 |
| 010 | V046 |
| 011 | V047 |
| 012 | V048 |
| 013, 014 | not used (V049 and V050 are the sync owner's) |
| 015 | V051 |
| 016 | V052 |
| 017–020 | V053–V056 (pending: the next free versions after the existing ones, in order) |
| 021 | V057 |
| 022 | V058 (pending; or the next free version after 021's) |
| 023 | V059 (pending; or the next free version after 022's) |

`016_advertising_platform.sql` is currently present in touchline-api only. Mirror it unchanged to touchline-sync as V052 before applying that repository's Flyway migration or enabling ads in production.

Change both copies together. From 007 on, file NNN is Flyway V(NNN+36). V039–V041, V049 (operations, renamed from V042) and V050 (API handoff fixes) are the sync owner's, so 013 and 014 are skipped here. The API's database tests apply the pinned Flyway set (`tests/db/flyway`) and then these files from 007 on (the API's, then the social 017–020), so a new file here is tested before it reaches touchline-sync. The social SQL behaviour checks (`tests/db/social/social_schema_test.sql`) run on top, as `social_api_user`.

The API code works before a new file is applied: it checks for new tables and columns (`Data/SchemaFeatures.cs`) and falls back to the old behaviour.

Rules for these files:

- Every file is safe to run twice (`IF NOT EXISTS`, guarded constraints, repeatable grants, seed rows skipped if present).
- Only the `app` schema and grants (the social files 017–020: only the `social` schema, its role and grants). Never write to `football` or `sync`. No `DELETE` or `DROP` on data tables.
- The `football` and `sync` schemas come from touchline-sync's Flyway migrations. The app-schema files above are mirrored there and are safe to rerun, so Flyway doesn't recreate or break anything applied by hand.
- If the SQL Editor offers to enable row-level security on new tables, any new table also needs a policy for `app_api_user` (see 005), or the API can't read or write it.
- Add new changes as the next number. Don't edit a file that has already been run; write a new one.

## Social migrations 017–020 (pending, for Phatu)

017–020 belong to the social module (moved unchanged from TouchlineZA-dev/social_interactive v0.2.0, where they were
001–004; only the header comments are new; [docs/social/README.md](../social/README.md)). **None of them is applied
anywhere yet.** The API runs fine without them while `Social__Enabled` is false (the default).

1. **Phatu applies them in touchline-sync** as the next free Flyway versions after the existing ones (V053–V056 if those
   are still free, by the NNN+36 rule below), **in order** 017, 018, 019, 020, with an owner account. Each is safe to rerun.
   Unlike the files above, they create the `social` schema (not `app`) and a role, and grant `social_api_user` SELECT on the
   `football` tables it reads and on a few `app.users` columns.
2. **The `social_api_user` password** is set by Phatu in the Supabase SQL editor only (`ALTER ROLE social_api_user WITH
   LOGIN PASSWORD '…'`), stored in the password manager, and given to the host as `ConnectionStrings__Social`. It is
   never written in a migration, a file or a ticket.
3. **The term import runs after 020**, by Phatu, with the owner role (never `social_api_user`), dry run first:

   ```bash
   LANGUAGE_IMPORT_CONNECTION="<owner connection, from the password manager>" scripts/social/import-language-terms.sh --dry-run --i-am-phatu
   LANGUAGE_IMPORT_CONNECTION="<owner connection, from the password manager>" scripts/social/import-language-terms.sh --i-am-phatu
   ```

   It prints counts only, never terms. The term sheet is never committed (`.gitignore` covers `*.xlsx`, `*.csv` exports of
   it). Until it runs, nothing is blocked by language or links.

## Social migration 022 (pending, for Phatu)

`022_social_fan_zone.sql` comes **after 021** (021 is the fantasy valuation migration, not social). Apply it after 017–020
with an owner account; it's safe to rerun. It adds append-only tables with the same triggers as 017–020 (no UPDATE, DELETE
or TRUNCATE for any role, signed rows tied to the ledger), two views, `social.rooms.closed_at`, and grants
`social_api_user` SELECT/INSERT on the new tables, UPDATE on `social.rooms (name, invite_code, closed_at)` (the room guard
allows only a private, open room's owner changes) and SELECT on `app.users.created_at`. Nothing is deleted or rewritten:
"remove" is a new signed `author_remove` record. Until 022 is live the new routes answer 503 `schema_not_ready` and
everything else works as before. Its SQL behaviour checks are `tests/db/social/fan_zone_schema_test.sql`.

## Social migration 023 (pending, for Phatu)

`023_social_halftime_awards.sql` comes **after 022**. Apply it with an owner account; it's safe to rerun. It adds append-only
tables for half-time moments, switches and snapshots, Man of the Match and Man of the Weekend votes and results (the same
triggers: no UPDATE, DELETE or TRUNCATE for any role; signed rows tied to the ledger), allows the `switch` post kind and six
new ledger record types, and grants `social_api_user` SELECT on `football.player_lineups`, `football.match_events`,
`football.players`, `app.gameweeks` and `app.fixture_gameweek_assignments` (with read policies in case row-level security
is on). Until 023 is live the new routes answer 503 `schema_not_ready` and the insight has no half-time section. Its SQL
behaviour checks are `tests/db/social/halftime_awards_schema_test.sql`.
