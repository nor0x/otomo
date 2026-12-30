#!/usr/bin/env bash
# Starts a throwaway otomo server for Playwright: fresh data dir, built SPA, port $OTOMO_E2E_PORT.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
PORT="${OTOMO_E2E_PORT:-5290}"
MOCK_PORT="${OTOMO_E2E_MOCK_PORT:-5291}"
MCP_PORT="${OTOMO_E2E_MCP_PORT:-5292}"
DATA="$(mktemp -d -t otomo-e2e-XXXXXX)"
PIDS=()
cleanup() {
  for pid in "${PIDS[@]}"; do kill "$pid" 2>/dev/null || true; done
  wait 2>/dev/null || true
  rm -rf "$DATA"
}
trap cleanup EXIT
trap 'exit 143' TERM INT

if [[ "${OTOMO_E2E_SKIP_BUILD:-0}" != "1" ]]; then
  npm --prefix web run build >/dev/null
  npm --prefix web run build:avatar-gallery >/dev/null
  dotnet build src/Otomo.Server.Host --nologo -v quiet
  dotnet build tests/Otomo.MockProvider --nologo -v quiet
fi

# An OpenAI-compatible mock provider the tests connect to (spec 04 MP-10), plus the HTTP MCP fixture (spec 13 MC-09).
dotnet run --project tests/Otomo.MockProvider --no-build --no-launch-profile -- "http://127.0.0.1:$MOCK_PORT" "$MCP_PORT" &
PIDS+=($!)

export ASPNETCORE_ENVIRONMENT=Development
export OTOMO__DATADIR="$DATA"
export OTOMO__URLS="http://127.0.0.1:$PORT"
export OTOMO__SPAROOT="$ROOT/web/build"
# The fake sandbox engine (spec 09 §9.1): sandboxes, terminals and files without Docker. Testing only.
export OTOMO__SANDBOX__PROVIDER=Docker
export OTOMO__TESTING__ENABLEFAKESANDBOX=true
# Claude Code and Codex in the fake sandbox, replaying these transcripts (spec 08 EH-10); no vendor account is used.
export OTOMO__TESTING__FAKECLIDIR="$ROOT/tests/fixtures/fake-cli/e2e"
export OTOMO__TESTING__ENABLEFAKEPROVIDER=true
# Scripted models of the Fake provider: one per file, named after it (spec 19 §10). The demo screenshots use their own.
export OTOMO__TESTING__FAKESCRIPTSDIR="${OTOMO_E2E_SCRIPTS_DIR:-$ROOT/web/tests/e2e/scripts}"
# Every e2e file signs in; the production limit (a few per minute) would lock the later ones out.
export OTOMO__AUTH__RATELIMITPERMINUTE=100
# A gallery index (spec 26 HD-13): the server reads https://<host>/<path> from the fixture folder, never the network.
export OTOMO__TESTING__HOMEFETCHDIR="$ROOT/tests/fixtures/home-gallery"
export OTOMO__HOME__GALLERYINDEXES__0="https://gallery.test/index.json"
# The server update notice (spec 25 SU-05) reads the mock's releases list, never GitHub.
export OTOMO__UPDATES__RELEASESURL="http://127.0.0.1:$MOCK_PORT/github/releases"
# The CLI release check asks the mock's npm dist-tags (spec 28 §6.12), never npm itself.
export OTOMO__CLIACCOUNTS__REGISTRYURL="http://127.0.0.1:$MOCK_PORT/npm/"
dotnet run --project src/Otomo.Server.Host --no-build --no-launch-profile &
PIDS+=($!)
wait "${PIDS[-1]}"
