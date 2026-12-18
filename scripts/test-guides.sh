#!/usr/bin/env bash
# Runs the deployment guides (spec 22 DP-07) in containers, as far as they can run without accounts, public DNS or a
# clean machine: the commands of docs/guides/deploy-*.md and backup-restore.md, checked to be in the guides word for
# word (a command that changes in a guide must change here too).
#
# Usage: scripts/test-guides.sh [--only <phase,...>] [--image <tag>] [--no-build] [--server-archive <file>] [--keep]
#   --only            run only these phases (default: all, in this order):
#                       docs      the guides exist, are linked, and contain the commands this script runs
#                       compose   deploy-compose.md: compose up with the image, health on loopback only, uid 10001,
#                                 the generated setup token, the sandbox engine through the socket, data kept by down/up
#                       backup    backup-restore.md with compose (SQLite): backups through the API, copy off and back,
#                                 a wrong passphrase refused, stop → restore → start
#                       tailscale deploy-tailscale.md without Tailscale: an HTTPS proxy otomo does not trust, an
#                                 https PublicBaseUrl, a pairing code through the proxy
#                       caddy     deploy-caddy.md: the guide's Caddyfile with `tls internal` in front of a fresh server
#                                 with Proxy:Trusted (redirect, UI, setup token, Secure cookie, WebSocket 101)
#                       postgres  deploy-postgres.md and backup-restore.md: the postgres profile, pg_dump/pg_restore and
#                                 the archive restore
#                       systemd   deploy-bare-metal.md in a Debian 13 container with systemd as PID 1 (rootless
#                                 Podman): the archive, install-service, the user, enable --now, the UI, the hardening,
#                                 stop → restore → start, a restart as reboot; systemd-analyze verify and security
#   --image <tag>     the otomo-server image to test (default: build otomo-server:guides-test from this checkout)
#   --no-build        use --image (or otomo-server:guides-test) as it is
#   --server-archive  the linux-x64 server archive for the systemd phase (default: scripts/release.sh server builds one
#                     with the SPA into the work folder)
#   --keep            keep the work folder (it holds throwaway tokens and passwords of this run)
# Everything runs under names with this process ID (compose projects otomo-guides-<pid> and otomo-guides-pg-<pid>,
# containers otomo-guides-*-<pid>); cleanup removes exactly those, their volumes and networks, the Podman image built
# for the systemd phase, and the Debian image in Podman's store if this script loaded it there. The server image stays.
# Nothing is published beyond 127.0.0.1, no sandbox is started, the host's Docker socket is mounted only into the compose
# server (as the guide does), never into the systemd container.
# Needs: docker with the compose plugin, podman (rootless, cgroups v2) for systemd, systemd-analyze, curl, jq, python3,
# openssl, base64; the images caddy:2.11-alpine (pinned below), pgvector/pgvector:pg17 and debian:trixie-slim in Docker;
# for building: the Dockerfile's base images, the .NET SDK and npm.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
GUIDES="$ROOT/docs/guides"
CADDY_IMAGE="caddy:2.11-alpine@sha256:fc9cbc100585871d18d4e451cca7021785c90a7006087427ae5ceb3e4efe6424"
DEBIAN_IMAGE="debian:trixie-slim"
ALL_PHASES="docs compose backup tailscale caddy postgres systemd"
ONLY=""
IMAGE=""
BUILD=1
ARCHIVE=""
KEEP=0
while (( $# > 0 )); do
  case "$1" in
    --only) shift; ONLY="${1:?--only needs phases}" ;;
    --image) shift; IMAGE="${1:?--image needs a tag}" ;;
    --no-build) BUILD=0 ;;
    --server-archive) shift; ARCHIVE="${1:?--server-archive needs a file}" ;;
    --keep) KEEP=1 ;;
    -h|--help) sed -n '2,40p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done
PHASES="${ONLY//,/ }"
[[ -n "$PHASES" ]] || PHASES="$ALL_PHASES"
for p in $PHASES; do [[ " $ALL_PHASES " == *" $p "* ]] || { echo "unknown phase: $p" >&2; exit 2; }; done
wants() { [[ " $PHASES " == *" $1 "* ]]; }
[[ -n "$IMAGE" ]] || IMAGE="otomo-server:guides-test"

WORK="$(umask 077 && mktemp -d "${TMPDIR:-/tmp}/otomo-guides.XXXXXX")"
PROJECT="otomo-guides-$$"
PG_PROJECT="otomo-guides-pg-$$"
CADDY_CTR="otomo-guides-caddy-$$"
TS_CTR="otomo-guides-tsproxy-$$"
SYSTEMD_CTR="otomo-guides-systemd-$$"
SYSTEMD_IMAGE="localhost/otomo-guides-systemd:$$"
DEBIAN_LOADED=0
PASSED=0
FAILED=0
OWNER_EMAIL="owner@example.invalid"
OWNER_PASSWORD="$(openssl rand -hex 16)"
PASSPHRASE="$(openssl rand -hex 16)"
export OWNER_EMAIL OWNER_PASSWORD PASSPHRASE

cleanup() {
  local status=$?
  docker rm -f "$CADDY_CTR" "$TS_CTR" >/dev/null 2>&1 || true
  [[ ! -d "$WORK/compose" ]] || (cd "$WORK/compose" && COMPOSE_PROJECT_NAME="$PROJECT" docker compose down -v --remove-orphans >/dev/null 2>&1) || true
  [[ ! -d "$WORK/pg" ]] || (cd "$WORK/pg" && COMPOSE_PROJECT_NAME="$PG_PROJECT" docker compose down -v --remove-orphans >/dev/null 2>&1) || true
  if command -v podman >/dev/null; then
    podman rm -f -t 5 "$SYSTEMD_CTR" >/dev/null 2>&1 || true
    podman rmi -f "$SYSTEMD_IMAGE" >/dev/null 2>&1 || true
    (( ! DEBIAN_LOADED )) || podman rmi "docker.io/library/$DEBIAN_IMAGE" >/dev/null 2>&1 || true
  fi
  if (( KEEP )); then echo "work folder kept: $WORK" >&2; else rm -rf "$WORK"; fi
  exit "$status"
}
trap cleanup EXIT

log() { printf '\n== %s\n' "$*"; }
check() {
  local name="$1"
  shift
  if "$@" >>"$WORK/checks.log" 2>&1; then
    PASSED=$((PASSED + 1)); echo "ok   $name"
  else
    FAILED=$((FAILED + 1)); echo "FAIL $name"; tail -n 15 "$WORK/checks.log" | sed 's/^/     /'
  fi
}
fails() { ! "$@"; }
equals() { [[ "$1" == "$2" ]] || { printf 'expected [%s], got [%s]\n' "$2" "$1"; return 1; }; }
contains() { [[ "$1" == *"$2"* ]] || { printf 'expected to find [%s] in:\n%s\n' "$2" "$1"; return 1; }; }
die() { echo "test-guides.sh: $*" >&2; exit 1; }
free_port() { python3 -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()'; }

# --- Guide text --------------------------------------------------------------------------------------------------------
# guide_has <guide> <text>: the guide contains the text word for word.
guide_has() { grep -qF -- "$2" "$GUIDES/$1" || { echo "not in $1: $2"; return 1; }; }
# block <guide> <name>: the fenced block after <!-- test-guides: <name> -->.
block() {
  awk -v name="$2" '
    $0 == "<!-- test-guides: " name " -->" { want = 1; next }
    want && /^```/ { if (inside) exit; inside = 1; next }
    want && inside { print }' "$GUIDES/$1"
}
# in_compose <dir> <project> <command>: runs a shell command in a compose folder with this run's project name.
in_compose() { (cd "$1" && COMPOSE_PROJECT_NAME="$2" bash -c "$3"); }
# guide_run <guide> <dir> <project> <command>: a command of the guide as it is written, in <dir>, with this run's compose
# project and published port (in place of 8080). Fails unless the guide has the command word for word.
guide_run() {
  guide_has "$1" "$4" || return 1
  in_compose "$2" "$3" "${4//127.0.0.1:8080/127.0.0.1:$PORT}"
}

# --- HTTP --------------------------------------------------------------------------------------------------------------
# api <base> <jar> <method> <path> [json] [curl args...]: body in $WORK/body, headers in $WORK/headers, status in $STATUS.
# JSON goes through stdin, so no secret is on a command line.
STATUS=""
api() {
  local base="$1" jar="$2" method="$3" path="$4" data="${5-}"
  shift 4; (( $# == 0 )) || shift
  local args=(-sS -o "$WORK/body" -D "$WORK/headers" -w '%{http_code}' -X "$method" -b "$jar" -c "$jar"
    -H 'X-Otomo-Client: test-guides' "$@")
  if [[ -n "$data" ]]; then
    STATUS="$(printf '%s' "$data" | curl "${args[@]}" -H 'Content-Type: application/json' --data-binary @- "$base$path")"
  else
    STATUS="$(curl "${args[@]}" "$base$path")"
  fi
}
owner_json() { jq -n '{displayName: "Guide test", email: env.OWNER_EMAIL, password: env.OWNER_PASSWORD}'; }
login_json() { jq -n '{email: env.OWNER_EMAIL, password: env.OWNER_PASSWORD, rememberMe: false}'; }
# token_header < logs: the generated setup token as a curl header file (-H @file), never on a command line.
token_header() {
  sed -n 's/.*otomo setup token: \(ots_[A-Za-z0-9_-]*\).*/X-Otomo-Setup-Token: \1/p' | tail -n 1 > "$WORK/setup-header"
  [[ -s "$WORK/setup-header" ]]
}
setup_refused_without_token() {
  api "$1" "$WORK/jar-none" POST /api/setup "$(owner_json)"
  [[ "$STATUS" == 403 ]] && contains "$(cat "$WORK/body")" setup_token_invalid
}
setup_with_token() { api "$1" "$2" POST /api/setup "$(owner_json)" -H "@$WORK/setup-header"; equals "$STATUS" 201; }
login() { api "$1" "$2" POST /api/auth/login "$(login_json)"; equals "$STATUS" 204; }
create_secret() { api "$1" "$2" POST /api/secrets "$(jq -n --arg n "$3" '{name: $n, value: "guide-test-value"}')"; equals "$STATUS" 201; }
secrets_are() { api "$1" "$2" GET /api/secrets; equals "$(jq -r 'if type == "array" then . else .items end | .[].name' "$WORK/body" | sort | tr '\n' ' ')" "$3"; }
meta_has() { curl -fsS "$1/api/meta" | jq -e "$2" >/dev/null; }
# backup <base> <jar> <file var>: a backup with the passphrase; its file name in the variable.
backup() {
  local base="$1" jar="$2" id status
  api "$base" "$jar" POST /api/backup "$(jq -n '{passphrase: env.PASSPHRASE}')"
  [[ "$STATUS" == 202 ]] || { cat "$WORK/body"; return 1; }
  id="$(jq -r .backupId "$WORK/body")"
  for _ in $(seq 1 120); do
    api "$base" "$jar" GET "/api/backup/$id"
    status="$(jq -r .status "$WORK/body")"
    if [[ "$status" != Running ]]; then
      [[ "$status" == Completed ]] || { cat "$WORK/body"; return 1; }
      printf -v "$3" '%s' "$(jq -r .fileName "$WORK/body")"
      [[ "${!3}" == *.tar.gz.enc ]]
      return
    fi
    sleep 1
  done
  return 1
}

# --- Knowledge ---------------------------------------------------------------------------------------------------------
# One document indexed with the Fake provider's embedding model `embed` and found by a search. The provider is a test
# kind: this script turns it on in its own compose override and systemd drop-in, never in a guide.
FAKE_PROVIDER_ENV="OTOMO__TESTING__ENABLEFAKEPROVIDER"
KNOWLEDGE_TITLE="Guide test handbook"
KNOWLEDGE_MARKDOWN="$(printf '# Lighthouse\n\nThe lighthouse keeper feeds the cormorants at dawn and logs the tide at noon.\n')"
KNOWLEDGE_QUERY="who feeds the cormorants"
# <transport> <method> <path> [json]: prints the response body, fails on an error status.
host_call() {
  api "$KBASE" "$KJAR" "$1" "$2" "${3-}"
  [[ "$STATUS" == 2* ]] || { echo "$1 $2: $STATUS $(cat "$WORK/body")" >&2; return 1; }
  cat "$WORK/body"
}
container_call() {
  local data=()
  if [[ -n "${3-}" ]]; then put_file /root/request.json "$3"; data=(-H 'Content-Type: application/json' --data-binary @/root/request.json); fi
  podman exec "$SYSTEMD_CTR" curl -fsS -b /root/jar -c /root/jar -H 'X-Otomo-Client: t' -X "$1" "${data[@]}" "http://127.0.0.1:8080$2"
}
# knowledge_indexed <transport> <id var>: a Fake connection, a knowledge base on `embed` and the document, Ready within
# 120 s; the knowledge base's ID in the variable.
knowledge_indexed() {
  local call="$1" connection kb doc status=""
  connection="$($call POST /api/providers '{"name": "Guide test embeddings", "kind": "Fake"}' | jq -er .id)" || return 1
  kb="$($call POST /api/knowledge-bases "$(jq -n --arg c "$connection" '{name: "Guide test", embeddingModel: {connectionId: $c, modelId: "embed"}}')" | jq -er .id)" || return 1
  doc="$($call POST "/api/knowledge-bases/$kb/documents/text" "$(jq -n --arg t "$KNOWLEDGE_TITLE" --arg m "$KNOWLEDGE_MARKDOWN" '{title: $t, markdown: $m}')" | jq -er .id)" || return 1
  for _ in $(seq 1 120); do
    status="$($call GET "/api/knowledge-bases/$kb/documents/$doc" | jq -r '.status + " " + (.errorMessage // "")')"
    case "$status" in
      "Ready "*) printf -v "$2" '%s' "$kb"; return 0 ;;
      "Failed "*) echo "document: $status"; return 1 ;;
    esac
    sleep 1
  done
  echo "document: $status"; return 1
}
# knowledge_found <transport> <knowledge base>: the search's first hit is the document's chunk.
knowledge_found() {
  local result
  result="$($1 POST "/api/knowledge-bases/$2/search" "$(jq -n --arg q "$KNOWLEDGE_QUERY" '{query: $q, topK: 3}')")" || return 1
  equals "$(jq -r '.hits[0].documentTitle' <<<"$result")" "$KNOWLEDGE_TITLE" && contains "$(jq -r '.hits[0].text' <<<"$result")" "feeds the cormorants"
}

# --- Compose -----------------------------------------------------------------------------------------------------------
# set_env <file> <key> <value>: sets KEY=value, also where the template has it commented out.
set_env() {
  python3 -I - "$1" "$2" "$3" <<'PY'
import re, sys
path, key, value = sys.argv[1:]
lines = open(path).read().splitlines()
pattern = re.compile(r"^#?\s*" + re.escape(key) + "=")
for i, line in enumerate(lines):
    if pattern.match(line):
        lines[i] = f"{key}={value}"
        break
else:
    lines.append(f"{key}={value}")
open(path, "w").write("\n".join(lines) + "\n")
PY
}
# prepare_compose <dir> <port>: the guide's files and DOCKER_GID command, with this run's image and port.
prepare_compose() {
  mkdir -p "$1"
  cp "$ROOT/deploy/docker-compose.yml" "$1/docker-compose.yml"
  cp "$ROOT/deploy/.env.example" "$1/.env"
  chmod 600 "$1/.env"
  guide_run deploy-compose.md "$1" unused 'sed -i "s/^DOCKER_GID=.*/DOCKER_GID=$(stat -c %g /var/run/docker.sock)/" .env'
  set_env "$1/.env" OTOMO_IMAGE "$IMAGE"
  set_env "$1/.env" OTOMO_PORT "$2"
  # No release check against GitHub from a test server (spec 25).
  set_env "$1/.env" OTOMO_UPDATES_CHECK false
  # The test's own override (not the guide's): the Fake provider for the knowledge checks. `docker compose` reads it
  # next to docker-compose.yml.
  printf 'services:\n  otomo:\n    environment:\n      %s: "true"\n' "$FAKE_PROVIDER_ENV" > "$1/docker-compose.override.yml"
}
wait_healthy() {
  local container="$1" state
  for _ in $(seq 1 180); do
    state="$(docker inspect -f '{{.State.Status}} {{if .State.Health}}{{.State.Health.Status}}{{end}}' "$container" 2>/dev/null || true)"
    case "$state" in
      "running healthy") return 0 ;;
      exited*|dead*) docker logs --tail 40 "$container" 2>&1; return 1 ;;
    esac
    sleep 1
  done
  docker logs --tail 40 "$container" 2>&1
  return 1
}
published_on_loopback_only() {
  docker inspect -f '{{json .HostConfig.PortBindings}}' "$1" | jq -e '[.["8080/tcp"][].HostIp] | length > 0 and all(. == "127.0.0.1")'
}
spa_served() {
  curl -fsS -D "$WORK/spa-headers" -o "$WORK/spa.html" "$1/agents" &&
    grep -qi '<!doctype html' "$WORK/spa.html" && grep -qi "^content-security-policy: default-src 'self'" "$WORK/spa-headers"
}

# --- Build -------------------------------------------------------------------------------------------------------------
needs_image=0
for p in compose backup tailscale caddy postgres; do if wants "$p"; then needs_image=1; fi; done
if (( needs_image )); then
  if (( BUILD )); then
    log "Building $IMAGE from the checkout"
    docker build -q -t "$IMAGE" "$ROOT" >/dev/null
  fi
  docker image inspect "$IMAGE" >/dev/null || die "no image $IMAGE"
fi

# === docs ===============================================================================================================
if wants docs; then
  log "docs: the guides, their links and their marked blocks"
  linked() { [[ -f "$GUIDES/$1" ]] && grep -qF "docs/guides/$1" "$ROOT/readme.md" && grep -qF "$1" "$ROOT/deploy/README.md"; }
  for g in deploy-compose.md deploy-bare-metal.md deploy-tailscale.md deploy-caddy.md deploy-desktop.md deploy-postgres.md backup-restore.md; do
    check "$g exists and is linked from readme.md and deploy/README.md" linked "$g"
  done
  check "installing-apps.md no longer says the guides are still to come" fails grep -q "still to come" "$GUIDES/installing-apps.md"
  check "installing-apps.md links the bare-metal guide" guide_has installing-apps.md "deploy-bare-metal.md"
  check "the bare-metal guide shows one unit" equals "$(block deploy-bare-metal.md unit | grep -c '^ExecStart=')" 1
  check "the Caddy guide's Caddyfile proxies to loopback" contains "$(block deploy-caddy.md caddyfile)" "reverse_proxy 127.0.0.1:8080"
  check "the Tailscale guide pairs through Settings → Devices & pairing" guide_has deploy-tailscale.md "Devices & pairing"
  for g in deploy-compose.md deploy-bare-metal.md deploy-caddy.md; do
    check "$g keeps the defaults safe (loopback, setup token, T4 or proxy trust)" bash -c '
      grep -qF "127.0.0.1" "$1" && grep -qi "setup token" "$1" && grep -qE "T4|X-Forwarded" "$1"' _ "$GUIDES/$g"
  done
fi

# === compose ============================================================================================================
PORT="$(free_port)"
BASE="http://127.0.0.1:$PORT"
DIR="$WORK/compose"
MAIN="$PROJECT-otomo-1"
start_main() { in_compose "$DIR" "$PROJECT" 'docker compose up -d' >/dev/null 2>&1 && wait_healthy "$MAIN"; }
if wants compose || wants backup || wants tailscale || wants caddy; then
  log "compose: deploy-compose.md with $IMAGE on 127.0.0.1:$PORT"
  check "the guide's .env with DOCKER_GID" prepare_compose "$DIR" "$PORT"
  check "docker compose up -d" guide_run deploy-compose.md "$DIR" "$PROJECT" 'docker compose up -d'
  check "otomo becomes healthy" wait_healthy "$MAIN"
  check "docker compose ps shows it healthy" bash -c '[[ "$1" == *"(healthy)"* ]]' _ "$(guide_run deploy-compose.md "$DIR" "$PROJECT" 'docker compose ps')"
  check "/health/ready answers Healthy" equals "$(guide_run deploy-compose.md "$DIR" "$PROJECT" 'curl -fsS http://127.0.0.1:8080/health/ready')" Healthy
  check "the port is published on 127.0.0.1 only" published_on_loopback_only "$MAIN"
  check "the server runs as uid 10001" equals "$(docker exec "$MAIN" id -u)" 10001
  check "the guide's command shows the generated setup token" token_header \
    < <(guide_run deploy-compose.md "$DIR" "$PROJECT" 'docker compose logs otomo | grep "setup token"')
  check "/api/meta: needs setup with a token; the sandbox engine answers through the socket" \
    meta_has "$BASE" '.needsSetup == true and .setupTokenRequired == true and .features.sandbox == "available"'
  check "setup without the token is refused" setup_refused_without_token "$BASE"
  check "setup with the token creates the owner" setup_with_token "$BASE" "$WORK/jar"
  KBASE="$BASE"; KJAR="$WORK/jar"; KB=""
  check "a knowledge document is indexed (Fake embeddings, test override only)" knowledge_indexed host_call KB
  check "  and found by a search" knowledge_found host_call "$KB"
  check "the web UI is served with the SPA's CSP" spa_served "$BASE"
  check "docker compose down" guide_run deploy-compose.md "$DIR" "$PROJECT" 'docker compose down'
  check "docker compose up -d again" start_main
  check "the data stayed: no setup needed" meta_has "$BASE" '.needsSetup == false'
  check "the owner signs in" login "$BASE" "$WORK/jar"
  check "the knowledge document is still found" knowledge_found host_call "$KB"
fi

# === backup =============================================================================================================
RESTORE='docker compose run --rm --no-deps -T otomo restore /var/lib/otomo/backups/<backup file> --passphrase-file /dev/stdin --data-dir /var/lib/otomo --force'
# compose_restore <dir> <project> <file> <passphrase>: the guide's restore command for <file>, the passphrase on stdin.
compose_restore() {
  guide_has backup-restore.md "$RESTORE" || return 1
  printf '%s\n' "$4" | in_compose "$1" "$2" "${RESTORE//<backup file>/$3}"
}
copied_off() { guide_run backup-restore.md "$DIR" "$PROJECT" 'docker compose cp otomo:/var/lib/otomo/backups ./otomo-backups' >/dev/null 2>&1 && [[ -s "$DIR/otomo-backups/$1" ]]; }
if wants backup; then
  log "backup: backup-restore.md with compose (SQLite)"
  ENCRYPTED=""
  check "a secret before the backup" create_secret "$BASE" "$WORK/jar" before-backup
  check "a backup with a passphrase" backup "$BASE" "$WORK/jar" ENCRYPTED
  check "a secret after the backup" create_secret "$BASE" "$WORK/jar" after-backup
  check "the guide's command copies the backups off the server" copied_off "$ENCRYPTED"
  check "docker compose stop otomo" guide_run backup-restore.md "$DIR" "$PROJECT" 'docker compose stop otomo'
  # A backup from elsewhere goes back into the stopped server's volume; the restore reads it there.
  cp "$DIR/otomo-backups/$ENCRYPTED" "$DIR/$ENCRYPTED"
  COPY_IN='docker compose run --rm --no-deps -T --entrypoint tee otomo /var/lib/otomo/backups/<backup file> < ./<backup file> > /dev/null'
  check "the guide's command copies a backup back in, as the server's user" bash -c '
    grep -qF "$1" "$2" && cd "$3" && COMPOSE_PROJECT_NAME="$4" bash -c "${1//<backup file>/$5}" && rm "./$5"' _ \
    "$COPY_IN" "$GUIDES/backup-restore.md" "$DIR" "$PROJECT" "$ENCRYPTED"
  wrong_passphrase_refused() { compose_restore "$DIR" "$PROJECT" "$ENCRYPTED" wrong; [[ $? == 1 ]]; }
  check "a wrong passphrase is refused (exit 1)" wrong_passphrase_refused
  check "the restore with the passphrase on stdin" bash -c '[[ "$1" == *"Restored the backup"* ]]' _ \
    "$(compose_restore "$DIR" "$PROJECT" "$ENCRYPTED" "$PASSPHRASE" 2>&1)"
  check "docker compose start otomo" guide_run backup-restore.md "$DIR" "$PROJECT" 'docker compose start otomo'
  check "otomo becomes healthy" wait_healthy "$MAIN"
  check "the owner signs in" login "$BASE" "$WORK/jar"
  check "the secret from before the backup is back, the one after is gone" secrets_are "$BASE" "$WORK/jar" "before-backup "
  check "the knowledge document came back with the backup" knowledge_found host_call "$KB"
fi

# === tailscale ==========================================================================================================
if wants tailscale; then
  log "tailscale: an HTTPS proxy otomo does not trust, an https PublicBaseUrl, a pairing code through the proxy"
  TS_HOST="otomo-guides.example.ts.net"
  TS_PORT="$(free_port)"
  set_env "$DIR/.env" OTOMO_PUBLIC_BASE_URL "https://$TS_HOST"
  set_env "$DIR/.env" OTOMO_PROXY_TRUSTED false
  check "otomo restarts with the public address" start_main
  mkdir -p "$WORK/ts/curl"
  printf '%s {\n\ttls internal\n\treverse_proxy otomo:8080\n}\n' "$TS_HOST" > "$WORK/ts/Caddyfile"
  chmod 755 "$WORK/ts"; chmod 644 "$WORK/ts/Caddyfile"
  docker run -d --name "$TS_CTR" --network "${PROJECT}_default" -p "127.0.0.1:$TS_PORT:443" \
    -v "$WORK/ts/Caddyfile:/etc/caddy/Caddyfile:ro" "$CADDY_IMAGE" >/dev/null
  for _ in $(seq 1 30); do docker cp "$TS_CTR:/data/caddy/pki/authorities/local/root.crt" "$WORK/ts/root.crt" >/dev/null 2>&1 && break; sleep 1; done
  # curl finds the name and the local CA through this run's own .curlrc. A pairing code needs a fresh authentication
  # (D56): sign in, confirm the password, then ask for the code, as Settings → Devices & pairing does.
  printf 'resolve = %s:%s:127.0.0.1\ncacert = %s\n' "$TS_HOST" "$TS_PORT" "$WORK/ts/root.crt" > "$WORK/ts/curl/.curlrc"
  export CURL_HOME="$WORK/ts/curl" OTOMO_URL="https://$TS_HOST:$TS_PORT"
  check "/api/meta over HTTPS reports the https address" meta_has "$OTOMO_URL" ".publicBaseUrl == \"https://$TS_HOST\""
  ts_curl() { curl -fsS -b "$WORK/ts/otomo-cookies" -c "$WORK/ts/otomo-cookies" -H 'X-Otomo-Client: curl' -H 'Content-Type: application/json' "$@"; }
  pair_login() {
    login_json | ts_curl --data-binary @- "$OTOMO_URL/api/auth/login" >/dev/null &&
      jq -n '{password: env.OWNER_PASSWORD}' | ts_curl --data-binary @- "$OTOMO_URL/api/auth/confirm" >/dev/null
  }
  check "the owner signs in and confirms the password through the proxy" pair_login
  PAIR="$(ts_curl -d '{}' "$OTOMO_URL/api/devices/pairing" 2>>"$WORK/checks.log" | jq -r .qrPayload || true)"
  rm -f "$WORK/ts/otomo-cookies"
  check "a pairing code through the proxy has an otomo://pair link" bash -c '[[ "$1" =~ ^otomo://pair\?url=[A-Za-z0-9_-]+\&code=[A-Z0-9]{4}-[A-Z0-9]{4}$ ]]' _ "$PAIR"
  pair_url() {
    local b64; b64="$(printf '%s' "$1" | sed 's/.*url=\([^&]*\).*/\1/' | tr '_-' '/+')"
    while (( ${#b64} % 4 )); do b64+='='; done
    printf '%s' "$b64" | base64 -d
  }
  check "the link's url is the public https address" equals "$(pair_url "$PAIR")" "https://$TS_HOST"
  unset CURL_HOME
  docker rm -f "$TS_CTR" >/dev/null
fi

# === caddy ==============================================================================================================
# ccurl: curl in the server container's network namespace (the server image has curl), as this user (the cookie jar).
ccurl() {
  docker run --rm -i --user "$(id -u):$(id -g)" --network "container:$MAIN" -v "$WORK/caddy/w:/w" --entrypoint curl "$IMAGE" \
    --cacert /w/root.crt --resolve otomo.test:443:127.0.0.1 --resolve otomo.test:80:127.0.0.1 "$@"
}
redirects_to_https() { ccurl -sS -o /dev/null -D - http://otomo.test/ | tr -d '\r' | grep -qi '^location: https://otomo.test/'; }
setup_via_caddy() {
  owner_json | ccurl -sS -D /w/setup-headers -o /dev/null -c /w/jar -H 'X-Otomo-Client: t' -H "@/w/setup-header" \
    -H 'Content-Type: application/json' --data-binary @- https://otomo.test/api/setup &&
    head -n 1 "$WORK/caddy/w/setup-headers" | grep -q ' 201' &&
    grep -i '^set-cookie: otomo.auth=' "$WORK/caddy/w/setup-headers" | grep -qi '; secure'
}
setup_via_caddy_without_token() {
  equals "$(owner_json | ccurl -sS -o /dev/null -w '%{http_code}' -H 'X-Otomo-Client: t' -H 'Content-Type: application/json' --data-binary @- https://otomo.test/api/setup)" 403
}
websocket_upgrade() {
  local token out
  token="$(ccurl -fsS -b /w/jar -X POST 'https://otomo.test/hubs/events/negotiate?negotiateVersion=1' | jq -r .connectionToken)"
  [[ -n "$token" && "$token" != null ]] || return 1
  out="$(ccurl -sS -i --http1.1 -m 4 -b /w/jar -H 'Connection: Upgrade' -H 'Upgrade: websocket' -H 'Sec-WebSocket-Version: 13' \
    -H 'Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==' "https://otomo.test/hubs/events?id=$token" 2>/dev/null || true)"
  printf '%s\n' "$out" | head -n 1 | tee /dev/stderr | grep -q ' 101'
}
if wants caddy; then
  log "caddy: the guide's Caddyfile (with tls internal) in front of a fresh server with Proxy:Trusted"
  in_compose "$DIR" "$PROJECT" 'docker compose down -v' >/dev/null 2>&1
  set_env "$DIR/.env" OTOMO_PROXY_TRUSTED true
  set_env "$DIR/.env" OTOMO_PUBLIC_BASE_URL "https://otomo.test"
  check "a fresh server for the proxy" start_main
  mkdir -p "$WORK/caddy/w"
  block deploy-caddy.md caddyfile | sed 's/^otomo\.example\.com {$/otomo.test {\n\ttls internal/' > "$WORK/caddy/Caddyfile"
  check "the Caddyfile is the guide's with tls internal and the test name" \
    equals "$(cat "$WORK/caddy/Caddyfile")" "$(printf 'otomo.test {\n\ttls internal\n\treverse_proxy 127.0.0.1:8080\n}')"
  chmod 755 "$WORK/caddy" "$WORK/caddy/w"; chmod 644 "$WORK/caddy/Caddyfile"
  # Caddy shares the server container's network namespace, so 127.0.0.1:8080 is the server, as on a host.
  docker run -d --name "$CADDY_CTR" --network "container:$MAIN" -v "$WORK/caddy/Caddyfile:/etc/caddy/Caddyfile:ro" "$CADDY_IMAGE" >/dev/null
  for _ in $(seq 1 30); do docker cp "$CADDY_CTR:/data/caddy/pki/authorities/local/root.crt" "$WORK/caddy/w/root.crt" >/dev/null 2>&1 && break; sleep 1; done
  docker logs "$MAIN" 2>&1 | token_header
  cp "$WORK/setup-header" "$WORK/caddy/w/setup-header"
  check "http:// redirects to https://" redirects_to_https
  check "/health/ready over HTTPS" equals "$(ccurl -fsS https://otomo.test/health/ready)" Healthy
  check "the web UI over HTTPS" bash -c '[[ "$1" == *"<!doctype html"* || "$1" == *"<!DOCTYPE html"* ]]' _ "$(ccurl -fsS https://otomo.test/agents)"
  check "/api/meta reports the public address and needs a setup token" bash -c '
    jq -e ".publicBaseUrl == \"https://otomo.test\" and .needsSetup and .setupTokenRequired" <<<"$1"' _ "$(ccurl -fsS https://otomo.test/api/meta)"
  check "setup through the proxy without the token is refused" setup_via_caddy_without_token
  check "setup with the token sets a Secure cookie (the forwarded https was used)" setup_via_caddy
  check "a WebSocket upgrade to /hubs/events answers 101" websocket_upgrade
  docker rm -f "$CADDY_CTR" >/dev/null
fi

# === postgres ===========================================================================================================
if wants postgres; then
  log "postgres: the compose profile, pg_dump/pg_restore and the archive restore"
  MAIN_PORT="$PORT"
  PORT="$(free_port)"
  PG_BASE="http://127.0.0.1:$PORT"
  PG_DIR="$WORK/pg"
  PG_MAIN="$PG_PROJECT-otomo-1"
  check "the guide's .env with DOCKER_GID" prepare_compose "$PG_DIR" "$PORT"
  PG_PASSWORD="$(openssl rand -hex 24)"
  pg_lines="$(grep -E '^(OTOMO_DATABASE_PROVIDER|COMPOSE_PROFILES|PG_PASSWORD|OTOMO_DATABASE_CONNECTIONSTRING)=' "$GUIDES/deploy-postgres.md")"
  check "the guide has the four .env lines" equals "$(printf '%s\n' "$pg_lines" | wc -l)" 4
  while IFS='=' read -r key value; do set_env "$PG_DIR/.env" "$key" "${value//<password>/$PG_PASSWORD}"; done <<<"$pg_lines"
  check "docker compose up -d starts postgres and otomo" in_compose "$PG_DIR" "$PG_PROJECT" 'docker compose up -d'
  check "otomo becomes healthy on PostgreSQL" wait_healthy "$PG_MAIN"
  check "postgres publishes no port" equals "$(docker inspect -f '{{json .HostConfig.PortBindings}}' "$PG_PROJECT-postgres-1")" "{}"
  docker logs "$PG_MAIN" 2>&1 | token_header
  check "setup with the token" setup_with_token "$PG_BASE" "$WORK/pg-jar"
  psql_value() { in_compose "$PG_DIR" "$PG_PROJECT" "docker compose exec -T postgres psql -U otomo -d $1 -tAc \"$2\""; }
  check "the tables are in PostgreSQL" bash -c '(( $1 > 10 ))' _ "$(psql_value otomo "select count(*) from information_schema.tables where table_schema = 'public'")"
  check "no otomo_knowledge before the first knowledge base" equals "$(psql_value postgres "select count(*) from pg_database where datname = 'otomo_knowledge'")" 0
  KBASE="$PG_BASE"; KJAR="$WORK/pg-jar"; PG_KB=""
  check "a knowledge document is indexed (Fake embeddings, test override only)" knowledge_indexed host_call PG_KB
  check "  in the otomo_knowledge database otomo created" bash -c '(( $1 > 0 ))' _ \
    "$(psql_value otomo_knowledge "select count(*) from information_schema.tables where table_schema not in ('pg_catalog', 'information_schema')")"
  check "  and found by a search" knowledge_found host_call "$PG_KB"
  check "a secret before the backup" create_secret "$PG_BASE" "$WORK/pg-jar" pg-before
  PG_ARCHIVE=""
  check "an otomo backup in PostgreSQL mode" backup "$PG_BASE" "$WORK/pg-jar" PG_ARCHIVE
  for cmd in \
    'docker compose exec -T postgres pg_dump -U otomo --format=custom otomo > otomo.dump' \
    'docker compose exec -T postgres pg_dump -U otomo --format=custom otomo_knowledge > otomo_knowledge.dump'; do
    check "$cmd" guide_run backup-restore.md "$PG_DIR" "$PG_PROJECT" "$cmd"
  done
  check "a secret after the backup" create_secret "$PG_BASE" "$WORK/pg-jar" pg-after
  check "docker compose stop otomo" guide_run backup-restore.md "$PG_DIR" "$PG_PROJECT" 'docker compose stop otomo'
  check "the archive restore says to restore the databases" bash -c '[[ "$1" == *"pg_restore"* ]]' _ \
    "$(compose_restore "$PG_DIR" "$PG_PROJECT" "$PG_ARCHIVE" "$PASSPHRASE" 2>&1)"
  for cmd in \
    'docker compose exec -T postgres dropdb -U otomo otomo && docker compose exec -T postgres createdb -U otomo otomo' \
    'docker compose exec -T postgres dropdb -U otomo otomo_knowledge && docker compose exec -T postgres createdb -U otomo otomo_knowledge' \
    'docker compose exec -T postgres pg_restore -U otomo -d otomo < otomo.dump' \
    'docker compose exec -T postgres pg_restore -U otomo -d otomo_knowledge < otomo_knowledge.dump' \
    'docker compose start otomo'; do
    check "$cmd" guide_run backup-restore.md "$PG_DIR" "$PG_PROJECT" "$cmd"
  done
  check "otomo becomes healthy" wait_healthy "$PG_MAIN"
  check "the owner signs in" login "$PG_BASE" "$WORK/pg-jar"
  check "the secret from before the dump is back, the one after is gone" secrets_are "$PG_BASE" "$WORK/pg-jar" "pg-before "
  check "the knowledge document came back from its dump" knowledge_found host_call "$PG_KB"
  PORT="$MAIN_PORT"
fi

# === systemd ============================================================================================================
cx() { podman exec "$SYSTEMD_CTR" bash -c "$1"; }
# bguide / rguide <command>: a command of deploy-bare-metal.md / backup-restore.md as written, in /root of the container.
bguide() { guide_has deploy-bare-metal.md "$1" && cx "cd /root && VERSION='$VERSION' RID=linux-x64 && $1"; }
rguide() { guide_has backup-restore.md "$1" && cx "cd /root && $1"; }
wait_system() {
  local s
  for _ in $(seq 1 60); do
    s="$(podman exec "$SYSTEMD_CTR" systemctl is-system-running 2>/dev/null || true)"
    [[ "$s" == running || "$s" == degraded ]] && return 0
    sleep 1
  done
  echo "system state: $s"; return 1
}
wait_ready() {
  for _ in $(seq 1 90); do
    [[ "$(cx 'curl -fsS http://127.0.0.1:8080/health/ready' 2>/dev/null)" == Healthy ]] && return 0
    sleep 1
  done
  cx 'journalctl -u otomo --no-pager | tail -n 40'; return 1
}
# sapi <method> <path> [json file in the container]: the API inside the container with the cookie jar /root/jar.
sapi() {
  local data=(); [[ -z "${3-}" ]] || data=(-H 'Content-Type: application/json' --data-binary "@$3")
  podman exec "$SYSTEMD_CTR" curl -sS -b /root/jar -c /root/jar -H 'X-Otomo-Client: t' -X "$1" "${data[@]}" "http://127.0.0.1:8080$2"
}
put_file() { (umask 077 && printf '%s' "$2" > "$WORK/systemd/put"); podman cp "$WORK/systemd/put" "$SYSTEMD_CTR:$1"; rm -f "$WORK/systemd/put"; }
runs_as_otomo_with_docker() {
  cx 'pid=$(systemctl show -p MainPID --value otomo) && [[ $(ps -o user= -p "$pid") == otomo ]] &&
      gid=$(getent group docker | cut -d: -f3) && grep "^Groups:" /proc/$pid/status | grep -qw "$gid"'
}
listens_on_loopback_only() {
  # 127.0.0.1:8080 (0100007F:1F90) in state LISTEN (0A), and no wildcard listener on 8080.
  cx 'grep -q " 0100007F:1F90 00000000:0000 0A" /proc/net/tcp && ! grep -qE " 00000000:1F90 | 00000000000000000000000000000000:1F90 " /proc/net/tcp /proc/net/tcp6'
}
setup_in_container() {
  equals "$(podman exec "$SYSTEMD_CTR" curl -sS -o /dev/null -w '%{http_code}' -H 'X-Otomo-Client: t' -H 'Content-Type: application/json' --data-binary @/root/owner.json http://127.0.0.1:8080/api/setup)" 403 &&
    cx 'sed -n "s/^OTOMO__AUTH__SETUPTOKEN=/X-Otomo-Setup-Token: /p" /etc/otomo/otomo.env > /root/setup-header' &&
    equals "$(podman exec "$SYSTEMD_CTR" curl -sS -o /dev/null -w '%{http_code}' -c /root/jar -H 'X-Otomo-Client: t' -H @/root/setup-header -H 'Content-Type: application/json' --data-binary @/root/owner.json http://127.0.0.1:8080/api/setup)" 201
}
container_backup() {
  local id status b
  id="$(sapi POST /api/backup /root/backup.json | jq -r .backupId)"
  for _ in $(seq 1 60); do
    b="$(sapi GET "/api/backup/$id")"
    status="$(jq -r .status <<<"$b")"
    if [[ "$status" != Running ]]; then BFILE="$(jq -r .fileName <<<"$b")"; [[ "$status" == Completed && "$BFILE" == *.tar.gz.enc ]]; return; fi
    sleep 1
  done
  return 1
}
container_secrets_are() {
  sapi POST /api/auth/login /root/login.json >/dev/null &&
    equals "$(sapi GET /api/secrets | jq -r 'if type == "array" then . else .items end | .[].name' | sort | tr '\n' ' ')" "$1"
}
BRESTORE='sudo /opt/otomo/otomo-server restore /var/lib/otomo/backups/<backup file> --passphrase-file /dev/stdin --data-dir /var/lib/otomo --force && sudo chown -R otomo:otomo /var/lib/otomo'
bare_restore() {
  guide_has backup-restore.md "$BRESTORE" || return 1
  cx "cat /root/passphrase | ${BRESTORE//<backup file>/$BFILE}" | tee /dev/stderr | grep -q 'Restored the backup'
}
if wants systemd; then
  log "systemd: deploy-bare-metal.md in a Debian 13 container with systemd as PID 1 (rootless Podman)"
  command -v podman >/dev/null || die "the systemd phase needs podman"
  VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/Directory.Build.props")"
  if [[ -z "$ARCHIVE" ]]; then
    echo "Building the SPA and the linux-x64 server archive (scripts/release.sh server)"
    npm --prefix "$ROOT/web" run build >"$WORK/spa.log" 2>&1 || { tail -n 30 "$WORK/spa.log"; die "the SPA did not build"; }
    "$ROOT/scripts/release.sh" server linux-x64 --version "$VERSION" --spa "$ROOT/web/build" --out "$WORK/release" >"$WORK/release.log" 2>&1 \
      || { tail -n 30 "$WORK/release.log"; die "the server archive did not build"; }
    ARCHIVE="$WORK/release/assets/otomo-server-$VERSION-linux-x64.tar.gz"
  fi
  [[ -f "$ARCHIVE" ]] || die "no server archive: $ARCHIVE"
  VERSION="$(basename "$ARCHIVE" | sed -n 's/^otomo-server-\(.*\)-linux-x64\.tar\.gz$/\1/p')"
  [[ -n "$VERSION" ]] || die "not a linux-x64 server archive: $ARCHIVE"
  check "the archive has the SPA in wwwroot/ (D53)" bash -c 'tar -tzf "$1" | grep -qx "$2"' _ "$ARCHIVE" "otomo-server-$VERSION-linux-x64/wwwroot/index.html"

  if ! podman image exists "docker.io/library/$DEBIAN_IMAGE"; then
    docker save "$DEBIAN_IMAGE" | podman load -q >/dev/null
    DEBIAN_LOADED=1
  fi
  mkdir -p "$WORK/systemd"
  # The guide's prerequisites (step 1), as written with sudo, in the image.
  PREREQ="sudo apt-get install -y ca-certificates curl \"\$(apt-cache search --names-only '^libicu[0-9]+\$' | cut -d' ' -f1 | sort -V | tail -n 1)\""
  check "the guide's prerequisites command" guide_has deploy-bare-metal.md "$PREREQ"
  printf '%s\n' "$PREREQ" > "$WORK/systemd/prereq.sh"
  cat > "$WORK/systemd/Containerfile" <<EOF
FROM docker.io/library/$DEBIAN_IMAGE
COPY prereq.sh /tmp/prereq.sh
RUN apt-get update && apt-get install -y --no-install-recommends systemd systemd-sysv sudo jq procps \\
 && bash /tmp/prereq.sh && rm -rf /var/lib/apt/lists/* /tmp/prereq.sh \\
 && groupadd --system docker
STOPSIGNAL SIGRTMIN+3
CMD ["/sbin/init"]
EOF
  echo "Building the systemd test image (apt downloads Debian packages into it)"
  podman build -t "$SYSTEMD_IMAGE" "$WORK/systemd" >"$WORK/systemd-build.log" 2>&1 || { tail -n 30 "$WORK/systemd-build.log"; die "the systemd image did not build"; }
  grep -E "^(Need to get|After this operation|Summary|  Download size|  Space needed)" "$WORK/systemd-build.log" | sed 's/^/     apt: /' || true
  podman run -d --name "$SYSTEMD_CTR" --systemd=always --cap-add SYS_ADMIN "$SYSTEMD_IMAGE" >/dev/null
  check "systemd runs as PID 1" wait_system

  podman cp "$ARCHIVE" "$SYSTEMD_CTR:/root/"
  (cd "$(dirname "$ARCHIVE")" && sha256sum "$(basename "$ARCHIVE")") > "$WORK/systemd/SHA256SUMS"
  podman cp "$WORK/systemd/SHA256SUMS" "$SYSTEMD_CTR:/root/SHA256SUMS"
  put_file /root/owner.json "$(owner_json)"
  put_file /root/login.json "$(login_json)"
  put_file /root/backup.json "$(jq -n '{passphrase: env.PASSPHRASE}')"
  put_file /root/passphrase "$PASSPHRASE"$'\n'
  check "the archive's checksum" bguide 'sha256sum -c SHA256SUMS --ignore-missing'
  check "unpack into /opt/otomo" bguide 'sudo mkdir -p /opt/otomo && sudo tar -xzf "otomo-server-$VERSION-$RID.tar.gz" -C /opt/otomo --strip-components=1 --no-same-owner'
  check "install-service writes the unit and the environment file" bguide 'sudo /opt/otomo/otomo-server install-service'
  check "the unit equals the guide's" diff <(podman exec "$SYSTEMD_CTR" cat /etc/systemd/system/otomo.service) <(block deploy-bare-metal.md unit)
  check "the environment file is root's and 0600" equals "$(podman exec "$SYSTEMD_CTR" stat -c '%U %a' /etc/otomo/otomo.env)" "root 600"
  check "  with a generated setup token" cx 'grep -qE "^OTOMO__AUTH__SETUPTOKEN=ots_[A-Za-z0-9_-]{43}$" /etc/otomo/otomo.env'
  check "a second install-service does not replace the unit" fails cx '/opt/otomo/otomo-server install-service >/dev/null 2>&1'
  check "systemd-analyze verify accepts the unit" cx 'systemd-analyze verify /etc/systemd/system/otomo.service'
  check "the service user" bguide 'getent passwd otomo >/dev/null || sudo useradd --system --user-group --home-dir /var/lib/otomo --no-create-home --shell /usr/sbin/nologin otomo'
  check "the test's own drop-in turns on the Fake provider (not the guide's)" cx "mkdir -p /etc/systemd/system/otomo.service.d &&
    printf '[Service]\nEnvironment=$FAKE_PROVIDER_ENV=true\n' > /etc/systemd/system/otomo.service.d/test-guides.conf"
  check "systemctl enable --now otomo" bguide 'sudo systemctl daemon-reload && sudo systemctl enable --now otomo'
  check "/health/ready answers Healthy" wait_ready
  check "systemctl status otomo" bguide 'systemctl status otomo'
  check "the guide's health check" equals "$(bguide 'curl -fsS http://127.0.0.1:8080/health/ready')" Healthy
  check "the guide's command reads the setup token" bash -c '[[ "$1" == OTOMO__AUTH__SETUPTOKEN=ots_* ]]' _ "$(bguide 'sudo grep SETUPTOKEN /etc/otomo/otomo.env')"
  check "the server runs as otomo with the docker group" runs_as_otomo_with_docker
  check "it listens on 127.0.0.1:8080 only" listens_on_loopback_only
  check "the web UI is the archive's wwwroot/index.html (D53)" cx 'cmp <(curl -fsS http://127.0.0.1:8080/agents) /opt/otomo/wwwroot/index.html'
  check "the data folder is otomo's and 0750" equals "$(podman exec "$SYSTEMD_CTR" stat -c '%U %a' /var/lib/otomo)" "otomo 750"
  check "setup needs the token from the environment file" setup_in_container
  SYS_KB=""
  check "a knowledge document is indexed (Fake embeddings, test drop-in only)" knowledge_indexed container_call SYS_KB
  check "  and found by a search" knowledge_found container_call "$SYS_KB"
  check "systemd-analyze security rates the unit OK" bash -c '[[ "$1" =~ (OK|SAFE) ]] && echo "$1"' _ \
    "$(podman exec "$SYSTEMD_CTR" systemd-analyze security otomo --no-pager | tail -n 1)"
  BFILE=""
  check "a secret before the backup" bash -c '[[ "$1" == *bare-before* ]]' _ "$(put_file /root/s.json '{"name":"bare-before","value":"x"}'; sapi POST /api/secrets /root/s.json)"
  check "a backup with a passphrase" container_backup
  check "a secret after the backup" bash -c '[[ "$1" == *bare-after* ]]' _ "$(put_file /root/s.json '{"name":"bare-after","value":"x"}'; sapi POST /api/secrets /root/s.json)"
  check "stop the service" rguide 'sudo systemctl stop otomo'
  check "restore with the passphrase on stdin, then chown to otomo" bare_restore
  check "start the service" rguide 'sudo systemctl start otomo'
  check "otomo is ready again" wait_ready
  check "the secret from before the backup is back, the one after is gone" container_secrets_are "bare-before "
  check "the knowledge document came back with the backup" knowledge_found container_call "$SYS_KB"
  check "after the restore, the data folder belongs to otomo again" equals "$(podman exec "$SYSTEMD_CTR" find /var/lib/otomo -not -user otomo)" ""
  check "files of otomo only under /var/lib/otomo" equals "$(podman exec "$SYSTEMD_CTR" find / -xdev -user otomo -not -path '/var/lib/otomo*' 2>/dev/null)" ""
  podman restart -t 30 "$SYSTEMD_CTR" >/dev/null
  check "after a restart of the machine (the container), systemd runs again" wait_system
  check "  and starts otomo" wait_ready
  check "  and finds the knowledge document" knowledge_found container_call "$SYS_KB"
  check "the uninstall command" bguide 'sudo systemctl disable --now otomo && sudo rm /etc/systemd/system/otomo.service && sudo systemctl daemon-reload'
  check "  (nothing listens any more)" fails cx 'curl -fsS http://127.0.0.1:8080/health/ready'
fi

echo
echo "$PASSED passed, $FAILED failed"
(( FAILED == 0 ))
