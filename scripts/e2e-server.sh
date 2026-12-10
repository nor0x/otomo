#!/usr/bin/env bash
# Starts a throwaway otomo server for Playwright: fresh data dir, built SPA, port $OTOMO_E2E_PORT.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
PORT="${OTOMO_E2E_PORT:-5290}"
DATA="$(mktemp -d -t otomo-e2e-XXXXXX)"
trap 'rm -rf "$DATA"' EXIT

if [[ "${OTOMO_E2E_SKIP_BUILD:-0}" != "1" ]]; then
  npm --prefix web run build >/dev/null
  dotnet build src/Otomo.Server.Host --nologo -v quiet
fi

export ASPNETCORE_ENVIRONMENT=Development
export OTOMO__DATADIR="$DATA"
export OTOMO__URLS="http://127.0.0.1:$PORT"
export OTOMO__SPAROOT="$ROOT/web/build"
export OTOMO__SANDBOX__PROVIDER=None
export OTOMO__TESTING__ENABLEFAKEPROVIDER=true
exec dotnet run --project src/Otomo.Server.Host --no-build --no-launch-profile
