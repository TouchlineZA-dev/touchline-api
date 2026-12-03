#!/usr/bin/env bash
# Loads the team's term sheet into social.language_terms and social.link_rules (docs/social/local-testing.md, "Language and
# links"). It replaces both tables' contents in one transaction and prints counts only, never terms.
#
# Usage:
#   scripts/social/import-language-terms.sh [file.xlsx]                    the sheet (Terms and Links tabs)
#   scripts/social/import-language-terms.sh --csv <terms.csv> <links.csv>  or the two tabs saved as CSV
#   add --dry-run to only count, --i-am-phatu to load a database that isn't on this machine (sync team only).
# Without a file it uses the newest *.xlsx in your Downloads folder whose name contains "Language Terms".
# Connection: LANGUAGE_IMPORT_CONNECTION (an owner-role connection string), read from the environment only. For the
# local database (scripts/social/local-db.sh) that's the local superuser, e.g.
#   LANGUAGE_IMPORT_CONNECTION="Host=localhost;Port=55432;Database=touchline;Username=postgres;Password=..." scripts/social/import-language-terms.sh
# Never commit the sheet or exports of it (.gitignore covers *.xlsx, language_terms*.csv and Touchline_Language_Terms*).
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
PROJECT="$ROOT/tools/Touchline.Social.TermImport/Touchline.Social.TermImport.csproj"

args=()
file=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --csv) args+=(--terms-csv "${2:?--csv needs the terms file}" --links-csv "${3:?--csv needs the links file}"); file="csv"; shift 3 ;;
    --dry-run|--i-am-phatu) args+=("$1"); shift ;;
    -*) echo "Unknown option $1" >&2; exit 1 ;;
    *) file="$1"; shift ;;
  esac
done

if [[ -z "$file" ]]; then
  downloads="${USERPROFILE:-$HOME}/Downloads"
  if command -v cygpath >/dev/null 2>&1 && [[ -n "${USERPROFILE:-}" ]]; then downloads="$(cygpath -u "$USERPROFILE")/Downloads"; fi
  file="$(ls -t "$downloads"/*.xlsx 2>/dev/null | grep -i "language terms" | head -1 || true)"
  [[ -n "$file" ]] || { echo "No *Language Terms*.xlsx in $downloads. Download the sheet (File > Download > .xlsx) or pass a path." >&2; exit 1; }
  echo "Using the newest sheet in Downloads: $(basename "$file")"
fi
if [[ "$file" != "csv" ]]; then
  [[ -f "$file" ]] || { echo "No such file: $file" >&2; exit 1; }
  args=(--xlsx "$file" "${args[@]}")
fi

dotnet run --project "$PROJECT" --configuration Release -- "${args[@]}"
