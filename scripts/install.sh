#!/usr/bin/env bash
# Installs or updates otomo on a Linux server with Docker Compose: the steps of docs/guides/deploy-compose.md in one go.
#
#   curl -fsSL https://raw.githubusercontent.com/nor0x/otomo/main/scripts/install.sh | bash
#   curl -fsSL https://raw.githubusercontent.com/nor0x/otomo/main/scripts/install.sh | bash -s -- --postgres
#
# Options:
#   --dir <path>       where the compose file and .env go (default: ~/otomo)
#   --version <x.y.z>  install this release (default: the latest release)
#   --edge             install the image built from main (otomo-server:edge) instead of a release
#   --source           build the server and sandbox images from a checkout instead of pulling them (about 15 minutes
#                      and 10 GB of disk; the default while there is no release yet)
#   --image <ref>      use this server image as it is, e.g. a mirror (with --version it still picks the compose file)
#   --port <n>         the port on 127.0.0.1 (default: 8080)
#   --postgres         use the bundled PostgreSQL instead of SQLite (first install only)
#   --yes              answer yes to every question (installing Docker)
#
# Running it again updates: it keeps .env (secrets, database, port) and only changes the image, the compose file and,
# with --source, the checkout. otomo stays on 127.0.0.1; nothing is opened to the internet. Read docs/security.md: the
# server gets the Docker socket, which is root-equivalent on this machine, so give otomo a VM of its own.
set -euo pipefail

main() {
  local repo="nor0x/otomo"
  local raw="${OTOMO_INSTALL_RAW:-https://raw.githubusercontent.com/$repo}"
  local registry="ghcr.io/nor0x"
  local dir="$HOME/otomo" version="" mode="" image="" custom_image=0 port="" postgres=0 yes=0

  while (( $# > 0 )); do
    case "$1" in
      --dir) shift; dir="${1:?--dir needs a path}" ;;
      --version) shift; version="${1:?--version needs a version}"; version="${version#v}"; mode="release" ;;
      --edge) mode="edge" ;;
      --source) mode="source" ;;
      --image) shift; image="${1:?--image needs an image}"; custom_image=1; mode="${mode:-image}" ;;
      --port) shift; port="${1:?--port needs a number}" ;;
      --postgres) postgres=1 ;;
      --yes|-y) yes=1 ;;
      -h|--help)
        if [[ -f "${BASH_SOURCE[0]:-}" ]]; then sed -n '2,/^set -euo/p' "${BASH_SOURCE[0]}" | sed -n 's/^# \{0,1\}//p'
        else echo "Options: https://github.com/$repo/blob/main/scripts/install.sh"; fi
        return 0 ;;
      *) die "unknown option: $1 (see --help)" ;;
    esac
    shift
  done
  [[ -z "$port" || "$port" =~ ^[0-9]+$ ]] || die "--port needs a number"

  step "Checking this machine"
  [[ "$(uname -s)" == "Linux" ]] || die "this script installs otomo on a Linux server. On macOS and Windows use the desktop app: https://github.com/$repo/blob/main/docs/guides/deploy-desktop.md"
  case "$(uname -m)" in x86_64|amd64|aarch64|arm64) ;; *) die "otomo's images are built for amd64 and arm64, not $(uname -m)" ;; esac
  need curl
  need openssl
  check_resources
  ensure_docker "$yes"

  # What to install: a release, the edge image, or a build from source.
  local ref
  if [[ -z "$mode" ]]; then
    version="$(latest_release "$repo")"
    if [[ -n "$version" ]]; then mode="release"; else
      mode="source"
      note "There is no otomo release yet, so the images are built from source."
    fi
  fi
  [[ "$mode" == "release" && -z "$version" ]] && version="$(latest_release "$repo")"
  [[ "$mode" == "release" && -z "$version" ]] && die "there is no otomo release yet: use --source or --edge"
  case "$mode" in
    release) ref="v$version"; image="${image:-$registry/otomo-server:$version}" ;;
    edge) ref="main"; image="${image:-$registry/otomo-server:edge}" ;;
    image) ref="${version:+v$version}"; ref="${ref:-main}" ;;
    source) ref="main"; image="${image:-otomo-server:dev}" ;;
  esac

  step "Getting the files of $ref into $dir"
  mkdir -p "$dir"
  cd "$dir"
  fetch "$raw/$ref/deploy/docker-compose.yml" docker-compose.yml
  local first=0
  if [[ ! -f .env ]]; then
    first=1
    fetch "$raw/$ref/deploy/.env.example" .env
    chmod 600 .env
    set_env OTOMO_SETUP_TOKEN "$(openssl rand -hex 24)"
    if (( postgres )); then
      local pg; pg="$(openssl rand -hex 24)"
      set_env OTOMO_DATABASE_PROVIDER Postgres
      uncomment_env COMPOSE_PROFILES
      uncomment_env PG_PASSWORD
      uncomment_env OTOMO_DATABASE_CONNECTIONSTRING
      set_env PG_PASSWORD "$pg"
      set_env OTOMO_DATABASE_CONNECTIONSTRING "Host=postgres;Database=otomo;Username=otomo;Password=$pg"
    fi
  else
    chmod 600 .env
    note "Keeping the existing .env (secrets, database and port are not changed)."
    (( postgres )) && note "--postgres only applies to a first install; see docs/guides/deploy-postgres.md to move."
  fi
  set_env OTOMO_IMAGE "$image"
  set_env DOCKER_GID "$(stat -c %g /var/run/docker.sock)"
  [[ -n "$port" ]] && set_env OTOMO_PORT "$port"
  port="$(get_env OTOMO_PORT)"; port="${port:-8080}"

  if [[ "$mode" == "source" ]]; then
    build_from_source "$repo" "$dir/src"
  elif (( custom_image )) && "${DOCKER[@]}" image inspect "$image" >/dev/null 2>&1; then
    note "Using the local image $image."
  else
    step "Pulling $image"
    compose pull
  fi

  step "Starting otomo"
  compose up -d
  wait_ready "$port"

  local token; token="$(get_env OTOMO_SETUP_TOKEN)"
  printf '\n\033[1;32motomo is running\033[0m on http://127.0.0.1:%s (this machine only).\n\n' "$port"
  if (( first )); then
    printf 'From your own computer, open a tunnel and then http://localhost:%s:\n\n' "$port"
    printf '    ssh -L %s:127.0.0.1:%s %s@<this server>\n\n' "$port" "$port" "$(id -un)"
    printf 'Setup token (asked once, on the setup page): %s\n' "$token"
    printf 'Then add a model provider in Settings → Model providers and create your first agent.\n\n'
    printf 'For a permanent HTTPS address use Tailscale or Caddy:\n'
    printf '    https://github.com/%s/blob/main/docs/guides/deploy-tailscale.md\n' "$repo"
    printf '    https://github.com/%s/blob/main/docs/guides/deploy-caddy.md\n' "$repo"
  fi
  printf '\nFiles: %s (keep .env private). Logs: cd %s && docker compose logs -f otomo\n' "$dir" "$dir"
  printf 'Update: run this script again. Backups: https://github.com/%s/blob/main/docs/guides/backup-restore.md\n' "$repo"
}

step() { printf '\n\033[1m==> %s\033[0m\n' "$*"; }
note() { printf '    %s\n' "$*"; }
die() { printf '\033[1;31merror:\033[0m %s\n' "$*" >&2; exit 1; }
need() { command -v "$1" >/dev/null 2>&1 || die "$1 is required; install it first (e.g. sudo apt-get install -y $1)"; }

# Questions read from the terminal, also when the script itself comes through a pipe.
ask() {
  local question="$1" yes="$2" answer
  (( yes )) && return 0
  [[ -r /dev/tty ]] || die "$question Run again with --yes, or do it yourself first."
  read -r -p "$question [y/N] " answer </dev/tty || true
  [[ "$answer" =~ ^[Yy] ]]
}

DOCKER=(docker)
compose() { "${DOCKER[@]}" compose "$@"; }

ensure_docker() {
  local yes="$1"
  if ! command -v docker >/dev/null 2>&1; then
    ask "Docker is not installed. Install it with Docker's script (https://get.docker.com)?" "$yes" \
      || die "otomo needs Docker Engine with the compose plugin: https://docs.docker.com/engine/install/"
    curl -fsSL https://get.docker.com | sh_as_root
    if [[ "$(id -u)" != 0 ]]; then
      as_root usermod -aG docker "$(id -un)"
      note "Added $(id -un) to the docker group (log out and back in to use docker without sudo)."
    fi
  fi
  if ! docker info >/dev/null 2>&1; then
    if [[ "$(id -u)" != 0 ]] && command -v sudo >/dev/null 2>&1 && sudo docker info >/dev/null 2>&1; then
      DOCKER=(sudo docker)
      note "Using sudo for docker ($(id -un) is not in the docker group, or has not logged in again since)."
    else
      die "cannot reach the Docker engine. Is it running (sudo systemctl start docker)?"
    fi
  fi
  compose version >/dev/null 2>&1 || die "the Docker compose plugin is missing: https://docs.docker.com/compose/install/linux/"
  [[ -S /var/run/docker.sock ]] || die "/var/run/docker.sock is missing; rootless Docker and Podman need the steps in docs/guides/deploy-compose.md"
}

as_root() { if [[ "$(id -u)" == 0 ]]; then "$@"; else sudo "$@"; fi; }
sh_as_root() { if [[ "$(id -u)" == 0 ]]; then sh; else sudo sh; fi; }

check_resources() {
  local cpus mem_kb free_kb
  cpus="$(nproc 2>/dev/null || echo 0)"
  mem_kb="$(awk '/MemTotal/ {print $2}' /proc/meminfo 2>/dev/null || echo 0)"
  free_kb="$(df -Pk "$(docker_root)" 2>/dev/null | awk 'NR==2 {print $4}' || echo 0)"
  (( cpus >= 2 )) || note "Warning: $cpus CPU; otomo wants at least 2."
  (( mem_kb >= 3500000 )) || note "Warning: $(( mem_kb / 1024 )) MB of memory; otomo wants at least 4 GB."
  (( ${free_kb:-0} >= 25000000 )) || note "Warning: $(( ${free_kb:-0} / 1048576 )) GB free; the sandbox image alone is about 4.3 GB, plan for 30 GB."
}
docker_root() { if [[ -d /var/lib/docker ]]; then echo /var/lib/docker; else echo /; fi; }

# The newest release's version without the v, or nothing when there is none (prereleases are skipped).
latest_release() {
  [[ -n "${OTOMO_INSTALL_NO_RELEASE:-}" ]] && return 0
  curl -fsSL -H "Accept: application/vnd.github+json" "https://api.github.com/repos/$1/releases/latest" 2>/dev/null \
    | sed -n 's/^ *"tag_name": *"v\{0,1\}\([^"]*\)".*/\1/p' | head -1 || true
}

fetch() {
  local tmp; tmp="$(mktemp "$2.XXXXXX")"
  curl -fsSL -o "$tmp" "$1" || { rm -f "$tmp"; die "could not download $1"; }
  chmod 644 "$tmp"
  mv "$tmp" "$2"
}

get_env() { sed -n "s/^$1=//p" .env | tail -1; }
set_env() {
  local value="${2//\\/\\\\}"; value="${value//|/\\|}"; value="${value//&/\\&}"
  if grep -q "^$1=" .env; then sed -i "s|^$1=.*|$1=$value|" .env; else printf '%s=%s\n' "$1" "$2" >> .env; fi
}
uncomment_env() { sed -i "s|^# *$1=|$1=|" .env; }

build_from_source() {
  local repo="$1" src="$2"
  need git
  step "Building the images from source in $src (this takes a while)"
  if [[ -d "$src/.git" ]]; then
    git -C "$src" pull --ff-only
  else
    git clone --depth 1 "https://github.com/$repo.git" "$src"
  fi
  "${DOCKER[@]}" build -t otomo-server:dev "$src"
  "${DOCKER[@]}" buildx bake -f "$src/sandbox/images/docker-bake.hcl" --load
}

wait_ready() {
  local port="$1" i
  for (( i = 0; i < 90; i++ )); do
    if curl -fsS "http://127.0.0.1:$port/health/ready" >/dev/null 2>&1; then return 0; fi
    sleep 2
  done
  compose logs --tail 50 otomo >&2 || true
  die "otomo did not become ready within 3 minutes; the last log lines are above"
}

# The whole script is read before anything runs, so a download cut short by the pipe does nothing.
main "$@"
