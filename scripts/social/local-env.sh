#!/usr/bin/env bash
# Writes a .env for running touchline-api with the social module on, against the local database from
# scripts/social/local-db.sh. Everything in it is generated here and is for your machine only: random passwords for the
# local app_api_user and social_api_user, a random local token secret (so scripts/social/local-token.sh can sign test
# tokens) and new social integrity keys from tools/Touchline.Social.KeyGen. .env is gitignored; never commit it or
# paste it anywhere.
#
# Usage: scripts/social/local-env.sh [--force]
#   An existing .env is never overwritten without --force; with --force it is first copied to .env.bak-<time>
#   (gitignored), because .env also holds your main API settings (ConnectionStrings__Touchline).
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
ENV_FILE="$ROOT/.env"
PORT="${LOCAL_DB_PORT:-55432}"

if [[ -f "$ENV_FILE" ]]; then
  if [[ "${1:-}" != "--force" ]]; then
    echo ".env already exists (it may hold your main API settings). Run with --force to back it up and replace it." >&2
    exit 1
  fi
  backup="$ENV_FILE.bak-$(date +%Y%m%d%H%M%S)"
  cp "$ENV_FILE" "$backup"
  echo "Backed up the old .env to $(basename "$backup") (gitignored)."
fi

rand() { openssl rand -hex "$1"; }
SOCIAL_PASSWORD="$(rand 24)"
API_PASSWORD="$(rand 24)"
JWT_SECRET="$(rand 32)"

echo "Generating social integrity keys with tools/Touchline.Social.KeyGen..."
KEYS="$(dotnet run --project "$ROOT/tools/Touchline.Social.KeyGen" 2>/dev/null | grep -E '^Social__Integrity__')"

umask 077
cat > "$ENV_FILE" <<ENV
# Local-only settings written by scripts/social/local-env.sh. Never commit this file.
# The main API (app_api_user) and the social module (social_api_user) use separate connections, as in production.
ConnectionStrings__Touchline="Host=127.0.0.1;Port=$PORT;Database=touchline;Username=app_api_user;Password=$API_PASSWORD;SSL Mode=Disable"
ConnectionStrings__Social="Host=127.0.0.1;Port=$PORT;Database=touchline;Username=social_api_user;Password=$SOCIAL_PASSWORD;SSL Mode=Disable"
Social__Enabled=true

# Local tokens: the API accepts HS256 tokens signed with this secret (the legacy Supabase mode), so
# scripts/social/local-token.sh can make tokens for the seeded fans. Nothing listens on this URL; the API logs one
# "Could not fetch Supabase JWKS" error at the first request, which is expected locally.
Supabase__Url=http://127.0.0.1:54321
Supabase__JwtSecret=$JWT_SECRET

$KEYS

# Local runs: background workers poll quickly so you can watch the live feed and resolution happen.
Social__LiveFeed__PollSeconds=5
Social__IntegrityVerifier__PollSeconds=15
ENV
echo "Wrote $ENV_FILE (gitignored). Next: scripts/social/local-db.sh up"
