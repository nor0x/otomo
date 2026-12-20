#!/usr/bin/env bash
# Starts the otomo server (port 5280) and the web UI dev server (port 5173) with hot reload.
# Usage: ./scripts/dev.sh [--no-web] [--no-server] [--postgres] [--reset] [--rebuild-sandbox]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
# No install telemetry from @openuidev/lang-core when npm installs the web packages (spec 27 §8)
export OPENUI_TELEMETRY_DISABLED=1 DO_NOT_TRACK=1

RUN_WEB=1 RUN_SERVER=1 USE_POSTGRES=0 RESET=0 REBUILD_SANDBOX=0
for arg in "$@"; do
  case "$arg" in
    --no-web) RUN_WEB=0 ;;
    --no-server) RUN_SERVER=0 ;;
    --postgres) USE_POSTGRES=1 ;;
    --reset) RESET=1 ;;
    --rebuild-sandbox) REBUILD_SANDBOX=1 ;;
    -h|--help) sed -n '2,3p' "$0" | sed 's/^# //'; exit 0 ;;
    *) echo "Unknown option: $arg" >&2; exit 2 ;;
  esac
done

if [[ -t 1 ]]; then
  BOLD=$'\e[1m' RED=$'\e[31m' GREEN=$'\e[32m' YELLOW=$'\e[33m' BLUE=$'\e[34m' MAGENTA=$'\e[35m' RESET_C=$'\e[0m'
else
  BOLD='' RED='' GREEN='' YELLOW='' BLUE='' MAGENTA='' RESET_C=''
fi

row() { printf '  %-10s %s%-8s%s %s\n' "$1" "$2" "$3" "$RESET_C" "$4"; }
fail() { echo "${RED}$*${RESET_C}" >&2; exit 1; }

# --- 1. Prerequisites -------------------------------------------------------
echo "${BOLD}Checking prerequisites${RESET_C}"
DOCKER_OK=0

if DOTNET_VERSION="$(dotnet --version 2>/dev/null)"; then
  row ".NET SDK" "$GREEN" "ok" "$DOTNET_VERSION"
else
  row ".NET SDK" "$RED" "missing" "need the SDK pinned in global.json"
  fail "Install the .NET SDK from https://dot.net (version in global.json)."
fi

if NODE_VERSION="$(node --version 2>/dev/null)"; then
  NODE_MAJOR="${NODE_VERSION#v}"; NODE_MAJOR="${NODE_MAJOR%%.*}"
  if (( NODE_MAJOR >= 22 )); then
    row "Node.js" "$GREEN" "ok" "$NODE_VERSION"
  else
    row "Node.js" "$RED" "too old" "$NODE_VERSION (need 22+)"
    fail "Install Node.js 22 or newer from https://nodejs.org."
  fi
else
  row "Node.js" "$RED" "missing" ""
  fail "Install Node.js 22 or newer from https://nodejs.org."
fi

if NPM_VERSION="$(npm --version 2>/dev/null)"; then
  row "npm" "$GREEN" "ok" "$NPM_VERSION"
else
  row "npm" "$RED" "missing" ""
  fail "npm ships with Node.js; reinstall Node.js."
fi

if docker info >/dev/null 2>&1; then
  DOCKER_OK=1
  row "Docker" "$GREEN" "ok" "$(docker version --format '{{.Server.Version}}' 2>/dev/null || echo available)"
else
  row "Docker" "$YELLOW" "warning" "not reachable: sandboxes disabled"
  export OTOMO__SANDBOX__PROVIDER=None
fi

# A port still held (often by a server or vite left over from an earlier run) makes the server or vite fail to start.
port_owner() {
  if command -v ss >/dev/null 2>&1; then
    ss -Hltnp "sport = :$1" 2>/dev/null | sed -n 's/.*users:(("\([^"]*\)",pid=\([0-9]*\).*/\1, pid \2/p' | head -1 || true
  elif command -v lsof >/dev/null 2>&1; then
    lsof -nP -iTCP:"$1" -sTCP:LISTEN 2>/dev/null | awk 'NR == 2 { print $1 ", pid " $2 }' || true
  fi
}
port_busy() { (exec 3<>"/dev/tcp/127.0.0.1/$1") 2>/dev/null || (exec 3<>"/dev/tcp/::1/$1") 2>/dev/null; }
check_port() {
  if port_busy "$1"; then
    local owner; owner="$(port_owner "$1")"
    row "Port $1" "$RED" "in use" "${owner:-by another process} ($2)"
    fail "Port $1 is in use. Stop that process (an earlier dev.sh run may have left it) and try again."
  fi
  row "Port $1" "$GREEN" "free" "$2"
}
(( RUN_SERVER )) && check_port 5280 server
(( RUN_WEB )) && check_port 5173 web

# `dotnet watch` left over from an earlier run keeps rebuilding this checkout on every change (Linux: /proc).
if (( RUN_SERVER )) && [[ -d /proc ]]; then
  STALE=()
  for pid in $(pgrep -f 'dotnet-watch\.dll --project src/Otomo\.Server\.Host' 2>/dev/null); do
    if [[ "$(readlink "/proc/$pid/cwd" 2>/dev/null)" == "$ROOT" ]]; then
      STALE+=("$(ps -o pgid= -p "$pid" | tr -d ' ')")
    fi
  done
  if (( ${#STALE[@]} > 0 )); then
    row "Watchers" "$YELLOW" "warning" "${#STALE[@]} dotnet watch from earlier runs still rebuild this checkout"
    echo "             stop them with: kill -KILL -- $(printf -- '-%s ' "${STALE[@]}")"
  fi
fi
echo

# --- 2. Web dependencies ----------------------------------------------------
if (( RUN_WEB )); then
  if [[ ! -d web/node_modules ]] || [[ web/package-lock.json -nt web/node_modules/.package-lock.json ]]; then
    echo "${BOLD}Installing web dependencies${RESET_C}"
    npm --prefix web install
  fi
fi

# --- 3. Sandbox images ------------------------------------------------------
if (( DOCKER_OK )) && [[ -f sandbox/images/base/Dockerfile && -f sandbox/images/full/Dockerfile ]]; then
  if (( REBUILD_SANDBOX )) || ! docker image inspect otomo-sandbox-full:dev >/dev/null 2>&1; then
    echo "${BOLD}Building sandbox images${RESET_C}"
    docker build -f sandbox/images/base/Dockerfile -t otomo-sandbox-base:dev .
    docker build -f sandbox/images/full/Dockerfile -t otomo-sandbox-full:dev --build-arg BASE_IMAGE=otomo-sandbox-base:dev .
  fi
  export OTOMO__SANDBOX__BASEIMAGE=otomo-sandbox-full:dev
fi

# --- 4. PostgreSQL ----------------------------------------------------------
if (( USE_POSTGRES )); then
  (( DOCKER_OK )) || fail "--postgres needs Docker."
  echo "${BOLD}Starting PostgreSQL${RESET_C}"
  docker compose -f docker-compose.dev.yml up -d --wait postgres
  export OTOMO__DATABASE__PROVIDER=Postgres
  export OTOMO__DATABASE__CONNECTIONSTRING="Host=127.0.0.1;Port=5432;Database=otomo;Username=otomo;Password=otomo-dev"
fi

# --- 5. Reset ---------------------------------------------------------------
if (( RESET )); then
  read -r -p "Delete ./.data (database, blobs, keys)? [y/N] " answer
  if [[ "$answer" =~ ^[Yy]$ ]]; then rm -rf "$ROOT/.data"; echo "Deleted .data"; else echo "Kept .data"; fi
fi

# --- 6. Environment ---------------------------------------------------------
export ASPNETCORE_ENVIRONMENT=Development
export OTOMO__DATADIR="$ROOT/.data"
export OTOMO__URLS="http://127.0.0.1:5280"
export DOTNET_WATCH_RESTART_ON_RUDE_EDIT=1

# --- 7. Start ---------------------------------------------------------------
PIDS=()
WATCHER_PID=""
cleanup() {
  # Ignore further signals until the last kill: a second Ctrl+C (or a closed terminal) must not cut the cleanup short,
  # or dotnet watch's worker, which ignores SIGTERM, keeps running and rebuilding without a parent.
  trap '' INT TERM HUP
  trap - EXIT
  (( ${#PIDS[@]} > 0 )) && echo "${BOLD}Stopping${RESET_C} (up to 10 s)…" >&2
  [[ -n "$WATCHER_PID" ]] && kill "$WATCHER_PID" 2>/dev/null
  for pid in "${PIDS[@]}"; do
    kill -TERM -- "-$pid" 2>/dev/null || kill -TERM "$pid" 2>/dev/null || true
  done
  # Give the children up to 10 s to stop, then force their whole process groups.
  for _ in $(seq 1 20); do
    alive=0
    for pid in "${PIDS[@]}"; do kill -0 "$pid" 2>/dev/null && alive=1; done
    (( alive )) || break
    sleep 0.5
  done
  for pid in "${PIDS[@]}"; do kill -KILL -- "-$pid" 2>/dev/null || true; done
}
trap cleanup INT TERM HUP EXIT

prefix() { while IFS= read -r line; do printf '%s[%s]%s %s\n' "$2" "$1" "$RESET_C" "$line"; done; }

# Runs a command in its own process group (so Ctrl+C stops all its children) with tagged output.
start() {
  local tag="$1" color="$2"; shift 2
  setsid "$@" > >(prefix "$tag" "$color") 2>&1 < /dev/null &
  PIDS+=("$!")
}

(( RUN_SERVER )) && start server "$BLUE" dotnet watch --project src/Otomo.Server.Host --no-hot-reload
(( RUN_WEB )) && start web "$MAGENTA" npm --prefix web run dev

(( ${#PIDS[@]} > 0 )) || { echo "Nothing to start."; exit 0; }

# Print the URLs once everything answers.
(
  for _ in $(seq 1 240); do
    server_up=1 web_up=1
    (( RUN_SERVER )) && { curl -sf -o /dev/null http://127.0.0.1:5280/health/live || server_up=0; }
    if (( RUN_WEB )); then web_url=http://localhost:5173/; (( RUN_SERVER )) && web_url=http://localhost:5173/api/meta; curl -sf -o /dev/null "$web_url" || web_up=0; fi
    if (( server_up && web_up )); then
      echo
      echo "${GREEN}${BOLD}otomo is running${RESET_C}  UI: http://localhost:5173  API: http://127.0.0.1:5280  API docs: http://127.0.0.1:5280/api/docs"
      echo
      exit 0
    fi
    sleep 1
  done
) &
WATCHER_PID=$!

# --- 8. Exit when either child exits ---------------------------------------
set +e
wait -n "${PIDS[@]}"
code=$?
exit "$code"
