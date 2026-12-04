# Fan Zone on your machine, with no sign-in

This guide gets you from the local database to playing a whole match through Fan Zone on the web app and on a phone:
picks, kickoff, a goal, a red card, the half-time switch, full time, Man of the Match and Man of the Weekend. There's no
sign-in: development builds of the apps act as local test fans.

It builds on [local-testing.md](local-testing.md), which covers the tests, `.env` and the local database in detail.

**Local only.** Everything here runs on your machine:
- The simulator refuses any database or API that isn't on this machine. It also refuses a database without the local seed.
- `local-token.sh` refuses an env file whose `Supabase__Url` isn't local.
- The test-fan code is in development builds only. Production web builds are checked for it (`npm run check:no-dev-fans`), and release mobile bundles drop it.

Never point any of this at Supabase, Railway or production. Never commit `.env`, `.env.local` or a token.

## 1. The local API

Follow [local-testing.md](local-testing.md) steps 3–5:

```bash
scripts/social/local-env.sh        # .env with local-only passwords, token secret and signing keys
scripts/social/local-db.sh up      # Postgres in Docker on 127.0.0.1:55432: pinned schema, migrations through 023, seed
dotnet run --project src/Touchline.Api --launch-profile http
```

Three things to know about these steps:
- **If your `.env` holds real settings** (a Supabase connection string or URL), don't run the API with it. `local-env.sh --force` backs it up and replaces it. Or keep the local settings in another file and pass it with `SOCIAL_ENV_FILE`.
- **For a phone,** the API must listen on your network, not only on localhost: add `--urls http://0.0.0.0:5147`.
- **Local settings worth adding to the local `.env`:**
  - `Social__InsightCacheSeconds=2`: pages catch up with the simulator at once.
  - `Social__Insight__SnapshotPollSeconds=10`: the kickoff snapshot follows quickly.
  - `Football__PslSportmonksCompetitionId=9700001`: the main API's fixtures and teams routes use the seeded league, so the web app's match lists show the simulated matches.

**No Docker?** Any PostgreSQL 15+ on `127.0.0.1` works:
1. Apply `tests/db/flyway/V*.sql` in order.
2. Apply `docs/migrations/015`–`023`, the files `local-db.sh` picks.
3. Set the `app_api_user` and `social_api_user` passwords from your `.env`.
4. Run `scripts/social/local-seed.sql`.

Then give the simulator `SOCIAL_SIM_DB=psql` (the default without the Docker container), plus `PGPORT` and, if psql isn't on your PATH, `PSQL`.

## 2. Test fans

The seed (`scripts/social/local-seed.sql`) creates these fans. Re-running the seed resets their account ages.

| Fan | Username | `local-token.sh` name | What it's for |
|---|---|---|---|
| Mod Mpho | ModMpho | `mpho` | Moderator: the queue, hide and dismiss, the log |
| Fan Thabo | FanThabo | `thabo` | A normal fan with a 30-day-old account |
| New Lerato | NewLerato | `lerato` | Account under 24 hours old: her pick is saved but not counted in the split |
| Pick fans | PickFan01–12 | `fan01`–`fan12` | 30-day-old accounts the simulator uses to fill the win-prediction split |

The earlier fans `alice` (moderator), `bongani` and `chidi` are still there too.

A token (60 minutes by default):

```bash
scripts/social/local-token.sh thabo            # signed with Supabase__JwtSecret from .env
scripts/social/local-token.sh thabo 43200      # 30 days, for the apps' .env.local
SOCIAL_ENV_FILE=path/to/local.env scripts/social/local-token.sh mpho
```

## 3. The apps, without signing in (development builds only)

Both apps take a list of test fans and show a small floating **Test fan: <name> ▾** control in Fan Zone. Picking a fan swaps the token and reloads Fan Zone as that fan, on the same screen. Posting, picking, switching and voting all work with these tokens. The web app's own mock sign-in isn't involved.

The list is a JSON array of `{ "name", "token" }` in each app's `.env.local` (gitignored). Use 30-day tokens from step 2.

**Web** (`Touchline_Main/frontend/.env.local`):

```bash
VITE_SOCIAL_ENABLED=true
VITE_API_BASE_URL=http://localhost:5147/api/v1          # football data from the local API too
VITE_SOCIAL_API_BASE_URL=http://localhost:5147/api/v1
VITE_SOCIAL_DEV_FANS='[{"name":"Mod Mpho","token":"<mpho token>"},{"name":"Fan Thabo","token":"<thabo token>"},{"name":"New Lerato","token":"<lerato token>"}]'
```

Run `npm run dev` and open http://localhost:8080, then go to Fan Zone. The list is read only when `import.meta.env.DEV` is true.

To check that a production build has none of it, run `npm run check:no-dev-fans`. It builds in production mode with Fan Zone on and a made-up fan list, then fails if the switcher, its env var names, its storage key or the token appear in the output.

**Mobile** (`Touchline_Main/mobile-app/.env.local`):

```bash
EXPO_PUBLIC_API_BASE_URL=http://<this PC's Wi-Fi IP>:5147/api/v1
EXPO_PUBLIC_SOCIAL_ENABLED=true
EXPO_PUBLIC_SOCIAL_DEV_FANS='[{"name":"Mod Mpho","token":"<mpho token>"},{"name":"Fan Thabo","token":"<thabo token>"},{"name":"New Lerato","token":"<lerato token>"}]'
```

The list is read only when `__DEV__` is true. The code is required inside `if (__DEV__)` blocks, which Metro removes from release bundles.

To run it:
1. Run `npx expo start --lan`.
2. Open it in a **development build**. Expo Go can't run this app, because it uses `react-native-google-mobile-ads`, a native module Expo Go doesn't include.
3. To get a development build: `npx expo run:android` with the Android SDK installed and the phone plugged in, or an EAS development build. Install it once, then scan the QR code `expo start` shows.

**Phone checklist:**
- The phone and the PC are on the same Wi-Fi.
- The API listens on `0.0.0.0:5147`.
- Windows Firewall allows inbound TCP 5147 (the API) and 8081 (Metro) on that network. On a Wi-Fi network marked Public, run in an administrator PowerShell:
  ```powershell
  New-NetFirewallRule -DisplayName "Touchline local API 5147" -Direction Inbound -Protocol TCP -LocalPort 5147 -Action Allow -Profile Private,Public
  New-NetFirewallRule -DisplayName "Touchline Metro 8081" -Direction Inbound -Protocol TCP -LocalPort 8081 -Action Allow -Profile Private,Public
  ```
- To remove the rules afterwards: `Remove-NetFirewallRule -DisplayName "Touchline local API 5147","Touchline Metro 8081"`.

## 4. The match simulator

`scripts/social/simulate-match` plays the part of touchline-sync for a made-up match. It writes football data (the fixture, lineups, goals, cards and match state) straight to the local database. Anything signed, such as the pick fans' picks, goes through the local API with test tokens.

```bash
export SOCIAL_ENV_FILE=.env          # the env file local-token.sh signs with (default .env)
S=scripts/social/simulate-match

$S create              # a fixture between two seeded teams, kicking off in 10 minutes, lineups for both sides
$S picks 12            # PickFan01-12 pick: 6 home, 3 draw, 3 away (or --split 4/4/4)
$S kickoff             # kicks off now, 0-0: picks lock, the kickoff snapshot follows
$S goal home 20        # scorer and assist from the lineup, score updated
$S redcard away 38
$S halftime            # the half-time switch window opens
$S secondhalf          # the window closes and its snapshot is signed
$S fulltime            # the result counts; Man of the Match voting opens for 24 hours
$S endgameweek         # TESTING ONLY: closes the round's Man of the Match votes so Man of the Weekend opens
$S status              # the fixture, its events and what Fan Zone recorded
```

**How it works:**
- **Output:** each command prints what changed, then what Fan Zone now shows: picks, the split, the snapshots, switchers vs stickers, the result and the award windows.
- **Ids:** `create` prints the fixture id and its links (`#/fanzone/match/<id>` on the web, `touchlinesa://social/match?fixtureId=<id>` on the phone). It remembers the fixture and its gameweek (in `.git/social-sim`), so the other commands need no id. To act on another fixture, add `--fixture <id>`.
- **Rounds:** each `create` makes a new gameweek ("Sim round N"), so Man of the Weekend can be tested one match at a time. Use `create --same-round` to put several matches in one round. `create 30 --home 7003 --away 7001` sets the kickoff and the teams.
- **Man of the Match votes:** vote in the app between `fulltime` and `endgameweek`. A round with no votes closes with no winner, so Man of the Weekend has no candidates.
- **What `endgameweek` changes:** it moves each finished fixture's recorded full-time moment back past the voting window. That moment is an unsigned observation in `social.match_moments`, not a signed record, and the change needs the local superuser. The API then closes and signs the results itself. Every fixture in the round must have finished first.

**Settings:** `SOCIAL_API_URL` (default `http://localhost:5147`), `SOCIAL_SIM_DB` (`docker` or `psql`), `PGHOST` and `PGPORT` (psql mode, local only), `PSQL`, `SOCIAL_MOTM_HOURS` (default 24) and `SOCIAL_SIM_SETTLE` (seconds to wait before reading insight after a change, default 3).

## 5. Things to try with the apps

1. Before kickoff, pick as Fan Thabo. You see the split once you've picked, and only from 10 counted picks. Pick as New Lerato: her pick shows as hers but the counted total doesn't change.
2. After `halftime`: switch as Fan Thabo, who picked before kickoff in step 1, giving a reason. The switch post appears in the discussion. Fans without a pre-match pick can't switch.
3. After `secondhalf` and `fulltime`: the half-time snapshot, the switchers vs stickers line and "X% called it".
4. After `fulltime`: vote for Man of the Match as Thabo and Mpho, then run `endgameweek`. Man of the Weekend opens with the winner, and the Hall of Fame lists both awards.
5. As Mod Mpho: the moderator area (the shield in Fan Zone's header).

## Stopping

- **The apps:** press Ctrl+C in the `npm run dev` and `npx expo start` terminals.
- **The API:** press Ctrl+C.
- **The database:** `scripts/social/local-db.sh down` removes the container and its data. Use `reset` to start again.
- **Firewall rules:** if you added the rules in step 3, remove them as shown there.
