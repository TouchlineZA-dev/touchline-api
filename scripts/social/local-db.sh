#!/usr/bin/env bash
# A local Postgres 16 in Docker with the Touchline schema (tests/db/flyway), this repo's pending migrations (including
# the social ones, 017-020) and some seed data, for running the API with the social module on. Local only: it listens
# on 127.0.0.1, and the app_api_user and social_api_user passwords come from your .env (scripts/social/local-env.sh).
# Never point this script at a real database.
#
# Usage:
#   scripts/social/local-db.sh up                 start the database, apply the schema and migrations, seed it
#   scripts/social/local-db.sh seed               re-run scripts/social/local-seed.sql (moves the matches back to "now")
#   scripts/social/local-db.sh finish <fixtureId> <home> <away>
#                                                 mark a fixture full time with that score (as touchline-sync would)
#   scripts/social/local-db.sh psql               open psql as the local superuser
#   scripts/social/local-db.sh import [file.xlsx | --csv <terms.csv> <links.csv>] [--dry-run]
#                                                 load the team's term sheet into the local database (counts only)
#   scripts/social/local-db.sh reset              delete the database and build it again
#   scripts/social/local-db.sh down               stop and delete the container (and its data)
# LOCAL_DB_PORT (default 55432) changes the port; it must match the Port in .env.
set -euo pipefail
# Git Bash on Windows: don't rewrite container paths like /work into Windows paths.
export MSYS_NO_PATHCONV=1
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
CONTAINER="${LOCAL_DB_CONTAINER:-touchline-social-local}"
PORT="${LOCAL_DB_PORT:-55432}"
DB=touchline
FLYWAY="$ROOT/tests/db/flyway"

psql_in() { docker exec -i "$CONTAINER" psql -U postgres -d "$DB" -v ON_ERROR_STOP=1 -q "$@"; }

env_password() {
  [[ -f "$ROOT/.env" ]] || { echo "No .env: run scripts/social/local-env.sh first." >&2; exit 1; }
  grep -E "^ConnectionStrings__$1=" "$ROOT/.env" | tail -1 | sed -n 's/.*Password=\([^;"]*\).*/\1/p'
}

wait_ready() {
  # The image restarts the server once after its first-run setup; only TCP readiness means it's really up.
  for _ in $(seq 1 60); do
    if docker exec "$CONTAINER" pg_isready -q -h 127.0.0.1 -U postgres -d "$DB" 2>/dev/null; then return 0; fi
    sleep 1
  done
  echo "Postgres didn't become ready; see: docker logs $CONTAINER" >&2
  exit 1
}

seed() {
  psql_in < "$ROOT/scripts/social/local-seed.sql"
  echo "Seeded fixtures 7001-7004, teams 7001-7004, players 7001-7002 and fans alice (moderator), bongani, chidi."
}

# docs/migrations files that aren't in the pinned Flyway set yet: 007 and later whose Flyway version (NNN+36) is above
# the newest pinned one (the same rule as tests/Touchline.Api.Tests/Db/TestDatabase.cs).
pending_migrations() {
  local max n f
  max="$(printf '%s\n' "$FLYWAY"/V*.sql | sed -E 's#.*/V0*([0-9]+)__.*#\1#' | sort -n | tail -1)"
  # Read paths line by line, so a checkout folder with spaces works.
  while IFS= read -r f; do
    n="$(basename "$f" | cut -c1-3)"; n=$((10#$n))
    if (( n >= 7 && n + 36 > max )); then printf '%s\n' "$f"; fi
  done < <(printf '%s\n' "$ROOT"/docs/migrations/[0-9][0-9][0-9]_*.sql | sort)
}

up() {
  local social_pw api_pw
  social_pw="$(env_password Social)"
  api_pw="$(env_password Touchline)"
  [[ -n "$social_pw" && -n "$api_pw" ]] || { echo "Couldn't read both passwords (ConnectionStrings__Touchline and __Social) from .env." >&2; exit 1; }
  if docker ps -a --format '{{.Names}}' | grep -qx "$CONTAINER"; then
    echo "Container $CONTAINER already exists. Use 'scripts/social/local-db.sh reset' to rebuild it." >&2
    exit 1
  fi
  # The superuser password is random and thrown away: the scripts connect over the container's local socket.
  docker run -d --name "$CONTAINER" -p "127.0.0.1:$PORT:5432" \
    -e POSTGRES_PASSWORD="$(openssl rand -hex 24)" -e POSTGRES_DB="$DB" postgres:16 >/dev/null
  wait_ready

  echo "Applying the pinned Touchline schema (tests/db/flyway)..."
  while IFS= read -r f; do psql_in < "$f" >/dev/null; done < <(printf '%s\n' "$FLYWAY"/V*.sql | sort -V)
  echo "Applying pending docs/migrations (API, then social 017-020)..."
  while IFS= read -r f; do psql_in < "$f" >/dev/null; done < <(pending_migrations)
  # Local-only passwords from .env (fed on stdin so they never appear in a process list).
  printf "ALTER ROLE app_api_user WITH LOGIN PASSWORD '%s';\nALTER ROLE social_api_user WITH LOGIN PASSWORD '%s';\n" "$api_pw" "$social_pw" | psql_in
  seed
  echo "Database ready on 127.0.0.1:$PORT (database $DB). Next: dotnet run --project src/Touchline.Api"
}

finish() {
  local id="${1:?fixture id}" home="${2:?home score}" away="${3:?away score}"
  psql_in -c "UPDATE football.fixtures SET state_id = 5, home_score = $((home)), away_score = $((away)),
              starting_at = LEAST(starting_at, now() - interval '2 hours') WHERE id = $((id))"
  echo "Fixture $id is full time, $home-$away. Resolve Calls now with POST /api/v1/social/admin/resolve-now (as alice)."
}

# The term sheet import needs an owner-role connection. The container's superuser password is random and never stored,
# so set a fresh random one for this run only and hand it to the importer through the environment (never printed).
import_terms() {
  docker ps --format '{{.Names}}' | grep -qx "$CONTAINER" || { echo "The local database isn't running: scripts/social/local-db.sh up" >&2; exit 1; }
  local pw
  pw="$(openssl rand -hex 24)"
  psql_in -c "ALTER ROLE postgres PASSWORD '$pw'" >/dev/null
  LANGUAGE_IMPORT_CONNECTION="Host=127.0.0.1;Port=$PORT;Database=$DB;Username=postgres;Password=$pw;SSL Mode=Disable" \
    "$ROOT/scripts/social/import-language-terms.sh" "$@"
}

case "${1:-}" in
  up) up ;;
  import) shift; import_terms "$@" ;;
  seed) seed ;;
  finish) shift; finish "$@" ;;
  psql) docker exec -it "$CONTAINER" psql -U postgres -d "$DB" ;;
  reset) docker rm -f "$CONTAINER" >/dev/null 2>&1 || true; up ;;
  down) docker rm -f "$CONTAINER" >/dev/null && echo "Removed $CONTAINER." ;;
  *) sed -n '2,18p' "$0" | sed 's/^# \{0,1\}//'; exit 1 ;;
esac
