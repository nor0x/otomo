#!/usr/bin/env bash
# EF Core helper for both database providers.
#   ./scripts/ef.sh add <Name>   add a migration to Otomo.Persistence.Sqlite and Otomo.Persistence.Postgres
#   ./scripts/ef.sh check        fail if the model has changes without a migration (both providers)
#   ./scripts/ef.sh <args...>    run `dotnet ef <args>` for both providers
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
dotnet tool restore >/dev/null

ef() {
  local provider="$1"; shift
  local project="src/Otomo.Persistence.$provider"
  dotnet ef "$@" --project "$project" --startup-project "$project" --context OtomoDbContext -- --provider "$provider"
}

case "${1:-}" in
  add)
    [[ -n "${2:-}" ]] || { echo "usage: ef.sh add <Name>" >&2; exit 2; }
    for p in Sqlite Postgres; do ef "$p" migrations add "$2" --output-dir Migrations; done
    ;;
  check)
    for p in Sqlite Postgres; do
      echo "== $p"
      ef "$p" migrations has-pending-model-changes
    done
    ;;
  ""|-h|--help)
    sed -n '2,5p' "$0" | sed 's/^# //'
    ;;
  *)
    for p in Sqlite Postgres; do ef "$p" "$@"; done
    ;;
esac
