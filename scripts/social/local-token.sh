#!/usr/bin/env bash
# Prints a test access token for one of the fans seeded by scripts/social/local-seed.sql, signed with the local
# Supabase__JwtSecret from .env (the same shape as a Supabase token: sub, aud=authenticated, iss, exp).
# Local use only: the secret is the one scripts/social/local-env.sh generated for your machine.
#
# Usage: scripts/social/local-token.sh alice|bongani|chidi|newfan [minutes, default 60]
#   alice is a moderator; bongani and chidi are fans; newfan has no Touchline profile (expect 403 profile_required).
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
WHO="${1:?usage: scripts/social/local-token.sh alice|bongani|chidi|newfan [minutes]}"
MINUTES="${2:-60}"

case "$WHO" in
  alice)   SUB=00000000-0000-4000-8000-00000000a11c ;;
  bongani) SUB=00000000-0000-4000-8000-0000000b0a61 ;;
  chidi)   SUB=00000000-0000-4000-8000-00000000c41d ;;
  newfan)  SUB=00000000-0000-4000-8000-000000000ee0 ;;
  *) echo "unknown fan '$WHO' (alice, bongani, chidi or newfan)" >&2; exit 1 ;;
esac

value() { grep -E "^$1=" "$ROOT/.env" | tail -1 | cut -d= -f2- | sed -e 's/^"//' -e 's/"$//'; }
[[ -f "$ROOT/.env" ]] || { echo "No .env: run scripts/social/local-env.sh first." >&2; exit 1; }
SECRET="$(value Supabase__JwtSecret)"
URL="$(value Supabase__Url)"
[[ -n "$SECRET" && -n "$URL" ]] || { echo ".env has no Supabase__JwtSecret or Supabase__Url (run scripts/social/local-env.sh)." >&2; exit 1; }

b64url() { openssl base64 -A | tr '+/' '-_' | tr -d '='; }
NOW="$(date +%s)"
HEADER="$(printf '{"alg":"HS256","typ":"JWT"}' | b64url)"
PAYLOAD="$(printf '{"sub":"%s","aud":"authenticated","role":"authenticated","iss":"%s/auth/v1","iat":%d,"exp":%d}' \
  "$SUB" "${URL%/}" "$NOW" "$((NOW + MINUTES * 60))" | b64url)"
SIG="$(printf '%s.%s' "$HEADER" "$PAYLOAD" | openssl dgst -sha256 -hmac "$SECRET" -binary | b64url)"
printf '%s.%s.%s\n' "$HEADER" "$PAYLOAD" "$SIG"
