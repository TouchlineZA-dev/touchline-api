#!/usr/bin/env bash
# Prints a test access token for one of the fans seeded by scripts/social/local-seed.sql, signed with the local
# Supabase__JwtSecret from .env (the same shape as a Supabase token: sub, aud=authenticated, iss, exp).
# Local use only: the secret is the one scripts/social/local-env.sh generated for your machine, and the script refuses
# an env file whose Supabase__Url isn't on this machine.
#
# Usage: scripts/social/local-token.sh <fan> [minutes, default 60]
#   alice     moderator                 bongani, chidi   fans
#   mpho      ModMpho, moderator        thabo            FanThabo, a fan with a 30-day-old account
#   lerato    NewLerato, account under 24 hours old (her picks aren't counted in the split)
#   fan01 ... fan12                     PickFan01-12, 30-day-old accounts for filling the win-prediction split
#   newfan    no Touchline profile (expect 403 profile_required)
# SOCIAL_ENV_FILE picks another env file (default: .env at the repo root), e.g. .social-local/.env.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WHO="${1:?usage: scripts/social/local-token.sh <fan> [minutes] (alice, bongani, chidi, mpho, thabo, lerato, fan01-fan12, newfan)}"
MINUTES="${2:-60}"
ENV_FILE="${SOCIAL_ENV_FILE:-$ROOT/.env}"

case "$WHO" in
  alice)   SUB=00000000-0000-4000-8000-00000000a11c ;;
  bongani) SUB=00000000-0000-4000-8000-0000000b0a61 ;;
  chidi)   SUB=00000000-0000-4000-8000-00000000c41d ;;
  newfan)  SUB=00000000-0000-4000-8000-000000000ee0 ;;
  mpho)    SUB=00000000-0000-4000-8000-0000000a7001 ;;
  thabo)   SUB=00000000-0000-4000-8000-0000000a7002 ;;
  lerato)  SUB=00000000-0000-4000-8000-0000000a7003 ;;
  fan0[1-9]|fan1[0-2]) SUB="00000000-0000-4000-8000-0000000a71${WHO#fan}" ;;
  *) echo "unknown fan '$WHO' (alice, bongani, chidi, mpho, thabo, lerato, fan01-fan12 or newfan)" >&2; exit 1 ;;
esac

[[ -f "$ENV_FILE" ]] || { echo "No $ENV_FILE: run scripts/social/local-env.sh first." >&2; exit 1; }
value() { grep -E "^$1=" "$ENV_FILE" | tail -1 | cut -d= -f2- | sed -e 's/^"//' -e 's/"$//'; }
SECRET="$(value Supabase__JwtSecret)"
URL="$(value Supabase__Url)"
[[ -n "$SECRET" && -n "$URL" ]] || { echo "$ENV_FILE has no Supabase__JwtSecret or Supabase__Url (run scripts/social/local-env.sh)." >&2; exit 1; }
case "$URL" in
  http://127.0.0.1*|http://localhost*) ;;
  *) echo "$ENV_FILE's Supabase__Url isn't on this machine: local tokens are for a local API only." >&2; exit 1 ;;
esac

b64url() { openssl base64 -A | tr '+/' '-_' | tr -d '='; }
NOW="$(date +%s)"
HEADER="$(printf '{"alg":"HS256","typ":"JWT"}' | b64url)"
PAYLOAD="$(printf '{"sub":"%s","aud":"authenticated","role":"authenticated","iss":"%s/auth/v1","iat":%d,"exp":%d}' \
  "$SUB" "${URL%/}" "$NOW" "$((NOW + MINUTES * 60))" | b64url)"
SIG="$(printf '%s.%s' "$HEADER" "$PAYLOAD" | openssl dgst -sha256 -hmac "$SECRET" -binary | b64url)"
printf '%s.%s.%s\n' "$HEADER" "$PAYLOAD" "$SIG"
