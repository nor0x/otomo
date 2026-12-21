#!/usr/bin/env bash
# The steps of a release (spec 22 §5.5, DP-06, D51, D52). .github/workflows/release.yml calls these subcommands and adds
# only its own steps (checkout, secrets, uploads); the same commands make a local dry run.
#
# Usage: scripts/release.sh <command> [arguments]
#   version <tag>                    check a release tag (vM.m.p or vM.m.p-<label>.<n>, D46) and print version=,
#                                    prerelease=, major_minor= and image_tags= lines (for $GITHUB_OUTPUT)
#   set-version <version> [--root <dir>]
#                                    write the version into Directory.Build.props, web/package.json and
#                                    web/package-lock.json of the checkout (not committed; spec 22 §5.4)
#   server <rid> --version <v> --spa <dir> [--commit <sha>] [--sandbox-repository <repo>] [--out <dir>]
#          [--no-smoke-test]         publish the self-contained otomo-server for <rid> (D40), add the built SPA <dir>
#                                    as wwwroot/ (D53), start it once (/health/ready, /api/meta, the SPA) and archive
#                                    it into <out>/assets (default artifacts/release)
#   archive <rid> <folder> <version> [--out <dir>]
#                                    archive a publish folder as otomo-server-<version>-<rid>.tar.gz (.zip for win-*)
#   smoke-test <folder> <version>    start <folder>/otomo-server on a free loopback port with a throwaway data folder
#                                    and check /health/ready, the version in /api/meta, and that / and a deep link
#                                    serve <folder>/wwwroot/index.html (D53)
#   sbom <path-or-image> <file>      write an SPDX JSON SBOM with syft (a folder, an archive, or registry:<image>),
#                                    named after <file> without .spdx.json
#   sums <dir>                       write <dir>/SHA256SUMS over every file in <dir> (sha256sum format) and check it
#   changes <tag> [--out <file>]     the changes since the previous release tag (D84): written by DiffLog with
#                                    scripts/release-notes-prompt.txt when OPENAI_API_KEY is set, else (and when
#                                    DiffLog fails or writes nothing, with a warning) git-cliff's grouping of the
#                                    Conventional Commits (cliff.toml). release.yml puts them into the desktop app's
#                                    update package and into the notes. DiffLog is the pinned tool of
#                                    .config/dotnet-tools.json (--fetch-tools difflog); $OTOMO_DIFFLOG replaces it.
#   notes <tag> [--repository <owner/name>] [--assets <dir>] [--images <file>] [--changes <file>] [--out <file>]
#                                    release notes: install links, images with digests, the asset list, then the
#                                    changes since the previous release tag: <changes> (from `changes`), else
#                                    git-cliff's. They stand between <!-- otomo:changes --> markers, which the server
#                                    update notice reads. The tag need not exist (a dry run renders a pretend tag);
#                                    HEAD is the release commit. <images>: lines "<image>:<tag> <sha256:digest>".
#   check-ci <owner/name> <commit> [--wait-minutes <n>]
#                                    pass when a run of the CI workflow (ci.yml) for <commit>, started by a push or by
#                                    hand, succeeded; wait while one is queued or running (default 60 minutes); fail
#                                    otherwise. Pull-request runs do not count (they test a merge commit). Uses gh with
#                                    GH_TOKEN (actions: read).
#   dry-run [--tag <tag>] [--out <dir>] [--skip-android] [--skip-appimage] [--skip-sbom]
#                                    what release.yml does on Linux, locally, without images or a release: the
#                                    linux-x64 server archive, the AppImage built from it (with the changes as its
#                                    release notes), the debug-key APK, SBOMs, SHA256SUMS (checked), the changes and
#                                    the notes for the tag (default v<Directory.Build.props>) in <out> (default
#                                    artifacts/release). Changes no file of the checkout.
#   --fetch-tools [syft] [git-cliff] [actionlint] [difflog]
#                                    download the pinned tools (default: the first three) for this machine into the
#                                    tools folder and check their SHA-256; nothing else ever downloads them. difflog:
#                                    restore the dotnet tools of .config/dotnet-tools.json (NuGet checks them)
# The tools folder is artifacts/tools, or $OTOMO_TOOLS_DIR. Every use checks the tools' SHA-256 again.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TOOLS="${OTOMO_TOOLS_DIR:-$ROOT/artifacts/tools}"

usage() { sed -n '2,49p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }
die() { echo "release.sh: $*" >&2; exit 1; }

# --- Pinned tools (D52) ----------------------------------------------------------------------------------------------
# No associative arrays: the server job runs this script with macOS's bash 3.2 too.
SYFT_VERSION=1.57.2
GIT_CLIFF_VERSION=2.14.2
ACTIONLINT_VERSION=1.7.12

host_arch() {
  [[ "$(uname -s)" == Linux ]] || die "the pinned tools are Linux builds; this is $(uname -s)"
  case "$(uname -m)" in
    x86_64) echo x86_64 ;;
    aarch64|arm64) echo aarch64 ;;
    *) die "no pinned tools for $(uname -m)" ;;
  esac
}

# tool_archive <tool> <arch>: file name of the release asset; tool_url: where it comes from.
tool_archive() {
  local goarch=amd64
  [[ $2 == aarch64 ]] && goarch=arm64
  case "$1" in
    syft) echo "syft_${SYFT_VERSION}_linux_$goarch.tar.gz" ;;
    git-cliff) echo "git-cliff-$GIT_CLIFF_VERSION-$2-unknown-linux-gnu.tar.gz" ;;
    actionlint) echo "actionlint_${ACTIONLINT_VERSION}_linux_$goarch.tar.gz" ;;
    *) die "unknown tool: $1 (syft, git-cliff, actionlint)" ;;
  esac
}
tool_url() {
  local file
  file="$(tool_archive "$1" "$2")"
  case "$1" in
    syft) echo "https://github.com/anchore/syft/releases/download/v$SYFT_VERSION/$file" ;;
    git-cliff) echo "https://github.com/orhun/git-cliff/releases/download/v$GIT_CLIFF_VERSION/$file" ;;
    actionlint) echo "https://github.com/rhysd/actionlint/releases/download/v$ACTIONLINT_VERSION/$file" ;;
  esac
}
tool_sha256() {
  case "$1-$2" in
    syft-x86_64) echo ad92bd3ec1b94a3df01d4d0aec199afa9c42b72e86da436ff5f837914d32706b ;;
    syft-aarch64) echo 8efe605309c98798e1ee0cffdcf8c05ca26819b4cd44c0b03650f1e963e9bdb6 ;;
    git-cliff-x86_64) echo 24f397c733add5390fdceee3a2088588ab0d5f944ce00d34cb7029b888cf2db4 ;;
    git-cliff-aarch64) echo 69e208f6e4baef3a0f9b759d5f44223aa9336b86c691072a3d0c98d35a816e69 ;;
    actionlint-x86_64) echo 8aca8db96f1b94770f1b0d72b6dddcb1ebb8123cb3712530b08cc387b349a3d8 ;;
    actionlint-aarch64) echo 325e971b6ba9bfa504672e29be93c24981eeb1c07576d730e9f7c8805afff0c6 ;;
    *) die "no pinned SHA-256 for $1 on $2" ;;
  esac
}

# Checks the pinned archive and unpacks the tool's executable from it (once) into $TOOLS/<tool>-<version>/.
# Prints the executable's path. With --download, first fetches a missing archive.
tool() {
  local name="$1" download="${2:-}" arch archive file sha dir exe
  arch="$(host_arch)"
  archive="$(tool_archive "$name" "$arch")"
  file="$TOOLS/$archive"
  sha="$(tool_sha256 "$name" "$arch")"
  if [[ "$download" == --download && ! -f "$file" ]]; then
    mkdir -p "$TOOLS"
    echo "Downloading $(tool_url "$name" "$arch")" >&2
    curl -fsSL --retry 3 -o "$file.part" "$(tool_url "$name" "$arch")"
    mv "$file.part" "$file"
  fi
  [[ -f "$file" ]] || die "missing: $file (run: scripts/release.sh --fetch-tools $name)"
  echo "$sha  $file" | sha256sum -c --quiet - >/dev/null 2>&1 \
    || die "SHA-256 mismatch: $file (expected $sha); delete it and fetch again"
  dir="$TOOLS/${archive%.tar.gz}"
  case "$name" in
    git-cliff) exe="$dir/git-cliff-$GIT_CLIFF_VERSION/git-cliff" ;;
    *) exe="$dir/$name" ;;
  esac
  if [[ ! -x "$exe" ]]; then
    # The archive was checked above; only the one executable is taken out of it.
    rm -rf "$dir" && mkdir -p "$dir"
    case "$name" in
      git-cliff) tar -xzf "$file" -C "$dir" "git-cliff-$GIT_CLIFF_VERSION/git-cliff" ;;
      *) tar -xzf "$file" -C "$dir" "$name" ;;
    esac
    chmod 755 "$exe"
  fi
  echo "$exe"
}

fetch_tools() {
  local names=("$@")
  (( ${#names[@]} > 0 )) || names=(syft git-cliff actionlint)
  for name in "${names[@]}"; do
    if [[ "$name" == difflog ]]; then
      (cd "$ROOT" && dotnet tool restore >/dev/null) || die "dotnet tool restore failed"
      echo "difflog ready: dotnet tool run difflog"
      continue
    fi
    tool "$name" --download >/dev/null
    echo "$name ready: $(tool "$name")"
  done
}

# --- Versions (D46, spec 22 §5.4) ------------------------------------------------------------------------------------
# The tag form of D46 without build metadata (image tags cannot hold "+") and without leading zeros (SemVer).
VERSION_RE='^(0|[1-9][0-9]{0,2})\.(0|[1-9][0-9]?)\.(0|[1-9][0-9]?)(-([0-9A-Za-z-]+)\.(0|[1-9][0-9]?))?$'

check_version() {
  # C locale: [A-Za-z] means ASCII letters only.
  local v="$1" LC_ALL=C
  [[ "$v" =~ $VERSION_RE ]] || return 1
  # The prerelease number is at most 98 (99 orders a release after its prereleases, D46).
  [[ -z "${BASH_REMATCH[6]}" ]] || (( BASH_REMATCH[6] <= 98 ))
}

cmd_version() {
  (( $# == 1 )) || usage
  local tag="$1" v prerelease=false major_minor tags
  [[ "$tag" == v* ]] || die "not a release tag: $tag (v<version>)"
  v="${tag#v}"
  check_version "$v" || die "not a release version: $v (M.m.p or M.m.p-<label>.<n>, M ≤ 999, m, p ≤ 99, n ≤ 98; D46)"
  major_minor="${v%%-*}"
  major_minor="${major_minor%.*}"
  if [[ "$v" == *-* ]]; then
    prerelease=true
    tags="$v"
  else
    tags="$v $major_minor latest"
  fi
  printf 'version=%s\nprerelease=%s\nmajor_minor=%s\nimage_tags=%s\n' "$v" "$prerelease" "$major_minor" "$tags"
}

cmd_set_version() {
  local v="" root="$ROOT"
  while (( $# > 0 )); do
    case "$1" in
      --root) shift; root="${1:?--root needs a folder}" ;;
      -*) die "unknown option: $1" ;;
      *) [[ -z "$v" ]] || usage; v="$1" ;;
    esac
    shift
  done
  [[ -n "$v" ]] || usage
  check_version "$v" || die "not a release version: $v"
  local props="$root/Directory.Build.props"
  [[ "$(grep -c '<Version>[^<]*</Version>' "$props")" == 1 ]] || die "expected exactly one <Version> in $props"
  sed -i.bak "s|<Version>[^<]*</Version>|<Version>$v</Version>|" "$props" && rm -f "$props.bak"
  # npm writes package.json and the lock file's two root entries, keeping their formatting; no scripts, no git.
  (cd "$root/web" && npm version "$v" --no-git-tag-version --allow-same-version --ignore-scripts >/dev/null)
  grep -q "<Version>$v</Version>" "$props" || die "could not set the version in $props"
  echo "version $v set in Directory.Build.props, web/package.json and web/package-lock.json"
}

# --- Server binaries (D40) -------------------------------------------------------------------------------------------
server_exe() { if [[ "$1" == win-* ]]; then echo otomo-server.exe; else echo otomo-server; fi; }

check_rid() {
  case "$1" in
    linux-x64|linux-arm64|osx-arm64|win-x64) ;;
    *) die "not a release runtime ID: $1 (linux-x64, linux-arm64, osx-arm64, win-x64)" ;;
  esac
}

python() {
  local c
  for c in python3 python; do
    if command -v "$c" >/dev/null && "$c" -c 'import sys; sys.exit(sys.version_info[0] != 3)' >/dev/null 2>&1; then
      "$c" "$@"; return
    fi
  done
  die "missing: python3"
}

source_date_epoch() {
  if [[ -n "${SOURCE_DATE_EPOCH:-}" ]]; then echo "$SOURCE_DATE_EPOCH"
  elif git -C "$ROOT" rev-parse --git-dir >/dev/null 2>&1; then git -C "$ROOT" log -1 --format=%ct
  else echo 0
  fi
}

cmd_archive() {
  local rid="" folder="" v="" out="$ROOT/artifacts/release/assets" positional=()
  while (( $# > 0 )); do
    case "$1" in
      --out) shift; out="${1:?--out needs a folder}" ;;
      -*) die "unknown option: $1" ;;
      *) positional+=("$1") ;;
    esac
    shift
  done
  (( ${#positional[@]} == 3 )) || usage
  rid="${positional[0]}"; folder="${positional[1]}"; v="${positional[2]}"
  check_rid "$rid"
  check_version "$v" || die "not a release version: $v"
  [[ -d "$folder" ]] || die "no folder: $folder"
  [[ -f "$folder/$(server_exe "$rid")" ]] || die "not a server publish for $rid (no $(server_exe "$rid")): $folder"
  [[ "$rid" == win-* || -x "$folder/otomo-server" ]] || die "otomo-server is not executable in $folder"
  mkdir -p "$out"
  local name="otomo-server-$v-$rid" file
  if [[ "$rid" == win-* ]]; then file="$out/$name.zip"; else file="$out/$name.tar.gz"; fi
  rm -f "$file"
  # Python's tarfile and zipfile on every runner (GNU tar, bsdtar and Windows differ): sorted entries under one top
  # folder, the files' modes, owner root, the commit's time; no symbolic links.
  python - "$folder" "$name" "$file" "$(source_date_epoch)" <<'PY'
import gzip, io, os, stat, sys, tarfile, time, zipfile
src, top, dest, epoch = sys.argv[1], sys.argv[2], sys.argv[3], int(sys.argv[4])
entries = []
for dirpath, dirnames, filenames in os.walk(src):
    dirnames.sort()
    for n in sorted(dirnames + filenames):
        p = os.path.join(dirpath, n)
        if os.path.islink(p):
            sys.exit(f"symbolic link in the publish folder: {p}")
        entries.append(p)
entries.sort(key=lambda p: os.path.relpath(p, src).replace(os.sep, "/"))
def arc(p): return top + "/" + os.path.relpath(p, src).replace(os.sep, "/")
if dest.endswith(".zip"):
    with zipfile.ZipFile(dest, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        stamp = time.gmtime(max(epoch, 315532800))[:6]
        for p in [src] + entries:
            st = os.stat(p)
            name = top + "/" if p == src else arc(p) + ("/" if os.path.isdir(p) else "")
            info = zipfile.ZipInfo(name, stamp)
            info.external_attr = (stat.S_IMODE(st.st_mode) | (stat.S_IFDIR if os.path.isdir(p) else stat.S_IFREG)) << 16
            info.create_system = 3
            if os.path.isdir(p):
                z.writestr(info, b"")
            else:
                info.compress_type = zipfile.ZIP_DEFLATED
                with open(p, "rb") as f:
                    z.writestr(info, f.read(), compresslevel=9)
else:
    with open(dest, "wb") as raw, gzip.GzipFile(filename="", fileobj=raw, mode="wb", mtime=epoch, compresslevel=9) as gz, \
            tarfile.open(fileobj=gz, mode="w", format=tarfile.PAX_FORMAT) as t:
        for p in [src] + entries:
            info = t.gettarinfo(p, top if p == src else arc(p))
            info.uid = info.gid = 0
            info.uname = info.gname = ""
            info.mtime = epoch
            if info.isfile():
                with open(p, "rb") as f:
                    t.addfile(info, f)
            else:
                t.addfile(info)
PY
  echo "$file"
}

free_port() {
  python -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()'
}

cmd_smoke_test() {
  (( $# == 2 )) || usage
  local folder="$1" v="$2" exe port data log pid ok=0 meta expected spa=0
  exe="$folder/otomo-server"
  [[ -f "$exe" ]] || exe="$folder/otomo-server.exe"
  [[ -f "$exe" ]] || die "no otomo-server in $folder"
  [[ -f "$folder/wwwroot/index.html" ]] || die "no SPA in $folder/wwwroot (D53)"
  port="$(free_port)"
  data="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/otomo-smoke.XXXXXX")"
  log="$data.log"
  # Server mode on loopback, no sandbox engine (runners for macOS and Windows have none), a throwaway data folder.
  (cd "$folder" && exec env OTOMO__DATADIR="$data" OTOMO__URLS="http://127.0.0.1:$port" OTOMO__SANDBOX__PROVIDER=None OTOMO__UPDATES__CHECK=false \
    "$exe" >"$log" 2>&1) &
  pid=$!
  for _ in $(seq 1 90); do
    if curl -fs -o /dev/null "http://127.0.0.1:$port/health/ready"; then ok=1; break; fi
    kill -0 "$pid" 2>/dev/null || break
    sleep 1
  done
  if (( ok )); then
    meta="$(curl -fsS "http://127.0.0.1:$port/api/meta" || true)"
    # The server serves the SPA beside it by default (D53): / and a client route return its index.html.
    if curl -fsS -o "$data/root.html" "http://127.0.0.1:$port/" && cmp -s "$data/root.html" "$folder/wwwroot/index.html" &&
       curl -fsS -o "$data/deep.html" "http://127.0.0.1:$port/agents" && cmp -s "$data/deep.html" "$folder/wwwroot/index.html"; then
      spa=1
    fi
  fi
  kill "$pid" 2>/dev/null || true
  wait "$pid" 2>/dev/null || true
  if (( ! ok )); then
    tail -n 50 "$log" >&2
    rm -rf "$data" "$log"
    die "the server did not become ready"
  fi
  rm -rf "$data" "$log"
  # /api/meta reports M.m.p (the assembly version), without a prerelease label.
  expected="${v%%-*}"
  [[ "$meta" == *"\"serverVersion\":\"$expected\""* ]] || die "/api/meta does not report serverVersion $expected: $meta"
  (( spa )) || die "the server does not serve wwwroot/index.html at / and /agents"
  echo "smoke test passed: /health/ready, serverVersion $expected, the SPA"
}

cmd_server() {
  local rid="" v="" spa="" commit="" repository="" out="$ROOT/artifacts/release" smoke=1
  while (( $# > 0 )); do
    case "$1" in
      --version) shift; v="${1:?--version needs a value}" ;;
      --spa) shift; spa="${1:?--spa needs a folder}" ;;
      --commit) shift; commit="${1:?--commit needs a value}" ;;
      --sandbox-repository) shift; repository="${1:?--sandbox-repository needs a value}" ;;
      --out) shift; out="${1:?--out needs a folder}" ;;
      --no-smoke-test) smoke=0 ;;
      -*) die "unknown option: $1" ;;
      *) [[ -z "$rid" ]] || usage; rid="$1" ;;
    esac
    shift
  done
  [[ -n "$rid" && -n "$v" && -n "$spa" ]] || usage
  check_rid "$rid"
  check_version "$v" || die "not a release version: $v"
  [[ -f "$spa/index.html" ]] || die "not a built SPA (no index.html): $spa"
  local build="$out/build/server-$rid"
  local args=(-c Release -r "$rid" --self-contained -nologo -p:OpenApiGenerateDocuments=false "-p:Version=$v" -o "$build")
  [[ -z "$commit" ]] || args+=("-p:SourceRevisionId=$commit")
  # Releases name the repository and leave the tag empty, so the default sandbox image is the server's version (D36).
  [[ -z "$repository" ]] || args+=("-p:OtomoSandboxImageRepository=$repository" "-p:OtomoSandboxImageTag=")
  rm -rf "$build"
  echo "Publishing otomo-server $v for $rid into $build"
  dotnet publish "$ROOT/src/Otomo.Server.Host" "${args[@]}"
  rm -f "$build"/*.pdb
  # The server archive carries the SPA; a server-mode start serves wwwroot/ beside the executable (D53).
  mkdir -p "$build/wwwroot"
  cp -R "$spa"/. "$build/wwwroot/"
  (( ! smoke )) || cmd_smoke_test "$build" "$v"
  cmd_archive "$rid" "$build" "$v" --out "$out/assets"
}

# --- SBOMs, sums, notes ----------------------------------------------------------------------------------------------
cmd_sbom() {
  (( $# == 2 )) || usage
  local target="$1" file="$2" syft name
  syft="$(tool syft)"
  name="$(basename "$file" .spdx.json)"
  mkdir -p "$(dirname "$file")"
  # No update check; the SBOM names what it describes by the asset's name, not by a path on this machine.
  case "$target" in
    registry:*) ;;
    *) [[ -e "$target" ]] || die "nothing to scan: $target" ;;
  esac
  SYFT_CHECK_FOR_APP_UPDATE=false "$syft" scan "$target" --quiet --source-name "$name" \
    -o "spdx-json=$file"
  echo "$file"
}

cmd_sums() {
  (( $# == 1 )) || usage
  local dir="$1" f files=()
  [[ -d "$dir" ]] || die "no folder: $dir"
  while IFS= read -r f; do
    [[ "$f" == SHA256SUMS ]] && continue
    [[ "$f" =~ ^[A-Za-z0-9][A-Za-z0-9._+-]*$ ]] || die "not a release asset name: $f"
    [[ -f "$dir/$f" && ! -L "$dir/$f" ]] || die "not a plain file: $dir/$f (assets are one flat folder)"
    files+=("$f")
  done < <(cd "$dir" && LC_ALL=C ls -A)
  (( ${#files[@]} > 0 )) || die "no assets in $dir"
  (cd "$dir" && sha256sum -- "${files[@]}" > SHA256SUMS && sha256sum -c --quiet SHA256SUMS)
  echo "$dir/SHA256SUMS: ${#files[@]} files"
}

# The previous release tag before HEAD: for a release the latest earlier release (prereleases are folded into it), for
# a prerelease the latest earlier tag of either kind. Empty for the first release.
previous_tag() {
  local tag="$1" prerelease="$2" t
  while IFS= read -r t; do
    [[ "$t" == "$tag" ]] && continue
    check_version "${t#v}" || continue
    [[ "$prerelease" == true || "$t" != *-* ]] || continue
    git -C "$ROOT" merge-base --is-ancestor "$t" HEAD 2>/dev/null || continue
    echo "$t"; return
  done < <(git -C "$ROOT" tag --list 'v*' --sort=-creatordate --merged HEAD)
}

asset_line() {
  local f="$1"
  case "$f" in
    otomo-server-*-linux-x64.tar.gz) echo "- \`$f\`: the server for Linux x64 (bare metal, systemd)" ;;
    otomo-server-*-linux-arm64.tar.gz) echo "- \`$f\`: the server for Linux ARM64" ;;
    otomo-server-*-osx-arm64.tar.gz) echo "- \`$f\`: the server for macOS on Apple silicon" ;;
    otomo-server-*-win-x64.zip) echo "- \`$f\`: the server for Windows x64" ;;
    *.AppImage) echo "- \`$f\`: the Linux desktop app with its own server (not signed)" ;;
    *-android-debugkey.apk) echo "- \`$f\`: the Android app, signed with a build machine's debug key (no release keystore)" ;;
    *-android.apk) echo "- \`$f\`: the Android app, signed with the release key" ;;
    *-android.aab) echo "- \`$f\`: the Android app bundle for Google Play (does not install directly)" ;;
    releases.*.json) echo "- \`$f\`: the update feed the desktop app of this runtime reads (Velopack, spec 24)" ;;
    io.otomo.app-*-full.nupkg) echo "- \`$f\`: the desktop app as its update downloads it (Velopack full package)" ;;
    *.spdx.json) echo "- \`$f\`: SBOM (SPDX JSON)" ;;
    SHA256SUMS) echo "- \`$f\`: SHA-256 of every file above" ;;
    *) echo "- \`$f\`" ;;
  esac
}

# The release a tag describes: sets v, prerelease and prev (the previous release tag, empty for the first release).
# A tag that exists must be the commit the notes describe.
release_range() {
  local tag="$1" info
  info="$(cmd_version "$tag")"
  v="$(sed -n 's/^version=//p' <<<"$info")"
  prerelease="$(sed -n 's/^prerelease=//p' <<<"$info")"
  if git -C "$ROOT" rev-parse -q --verify "refs/tags/$tag" >/dev/null; then
    [[ "$(git -C "$ROOT" rev-parse "$tag^{commit}")" == "$(git -C "$ROOT" rev-parse HEAD)" ]] \
      || die "$tag is not HEAD: check out the tag first"
  fi
  prev="$(previous_tag "$tag" "$prerelease")"
}

# git-cliff's grouping of the Conventional Commits since <prev> (all of them without), without leading blank lines.
cliff_changes() {
  local tag="$1" prev="$2" cliff changes range=()
  [[ -z "$prev" ]] || range=("$prev..HEAD")
  cliff="$(tool git-cliff)"
  # Every tag is ignored: the commits since the previous release (one range, prereleases folded in) all become one
  # section named after this tag, also when the tag does not exist yet.
  changes="$(cd "$ROOT" && "$cliff" --config "$ROOT/cliff.toml" --tag "$tag" --ignore-tags '.*' --strip all \
    "${range[@]}" 2>/dev/null)" || die "git-cliff failed"
  if [[ -n "${changes//[[:space:]]/}" ]]; then printf '%s\n' "$changes" | sed '/./,$!d'; else echo "No user-facing changes."; fi
}

warn() {
  if [[ "${GITHUB_ACTIONS:-}" == true ]]; then echo "::warning::$*" >&2; else echo "release.sh: warning: $*" >&2; fi
}

# DiffLog's notes since <prev> into <file>; fails when DiffLog fails or writes nothing. Headings above ### become ###
# (the notes put the changes under their own ## heading); fenced code is left alone.
difflog_changes() {
  local prev="$1" file="$2" raw range=() difflog=()
  [[ -z "$prev" ]] || range=(--from "$prev")
  if [[ -n "${OTOMO_DIFFLOG:-}" ]]; then difflog=("$OTOMO_DIFFLOG"); else difflog=(dotnet tool run difflog --); fi
  raw="$(mktemp)"
  # The key reaches DiffLog through the environment only; its output goes to stderr, the notes to the file.
  if ! (cd "$ROOT" && "${difflog[@]}" generate --path "$ROOT" "${range[@]}" --to HEAD --format Markdown \
        --output "$raw" --system-prompt-file "$ROOT/scripts/release-notes-prompt.txt" >&2) \
     || [[ ! -s "$raw" ]] || [[ -z "$(tr -d '[:space:]' < "$raw")" ]]; then
    rm -f "$raw"
    return 1
  fi
  awk '/^[[:space:]]*(```|~~~)/ { fence = !fence }
       !fence && /^#{1,2} / { sub(/^#+ /, "### ") }
       { print }' "$raw" | sed '/./,$!d' > "$file"
  rm -f "$raw"
}

cmd_changes() {
  local tag="" out=""
  while (( $# > 0 )); do
    case "$1" in
      --out) shift; out="${1:?--out needs a file}" ;;
      -*) die "unknown option: $1" ;;
      *) [[ -z "$tag" ]] || usage; tag="$1" ;;
    esac
    shift
  done
  [[ -n "$tag" ]] || usage
  local v prerelease prev tmp
  release_range "$tag"
  tmp="$(mktemp)"
  if [[ -z "${OPENAI_API_KEY:-}" ]]; then
    echo "release.sh: no OPENAI_API_KEY; the changes come from git-cliff" >&2
    cliff_changes "$tag" "$prev" > "$tmp"
  elif ! difflog_changes "$prev" "$tmp"; then
    warn "DiffLog wrote no release notes; the changes come from git-cliff"
    cliff_changes "$tag" "$prev" > "$tmp"
  fi
  if [[ -n "$out" ]]; then
    mkdir -p "$(dirname "$out")"
    mv "$tmp" "$out"
    echo "$out"
  else
    cat "$tmp"
    rm -f "$tmp"
  fi
}

cmd_notes() {
  local tag="" repository="" assets="" images="" changes_file="" out=""
  while (( $# > 0 )); do
    case "$1" in
      --repository) shift; repository="${1:?--repository needs owner/name}" ;;
      --assets) shift; assets="${1:?--assets needs a folder}" ;;
      --images) shift; images="${1:?--images needs a file}" ;;
      --changes) shift; changes_file="${1:?--changes needs a file}" ;;
      --out) shift; out="${1:?--out needs a file}" ;;
      -*) die "unknown option: $1" ;;
      *) [[ -z "$tag" ]] || usage; tag="$1" ;;
    esac
    shift
  done
  [[ -n "$tag" ]] || usage
  local v prerelease prev link_base
  release_range "$tag"
  if [[ -n "$repository" ]]; then link_base="https://github.com/$repository/blob/$tag"; else link_base=""; fi
  link() {
    if [[ -n "$link_base" ]]; then echo "[$1]($link_base/$2)"
    elif [[ "$1" == "$2" ]]; then echo "\`$2\`"
    else echo "$1 (\`$2\`)"
    fi
  }

  # The Android app is in a release only when release.yml built it (RELEASE_ANDROID, D78).
  local android=false
  if [[ -n "$assets" ]] && compgen -G "$assets/otomo-*-android*.apk" >/dev/null; then android=true; fi

  local changes
  if [[ -n "$changes_file" ]]; then
    [[ -s "$changes_file" ]] || die "no changes in $changes_file"
    changes="$(sed '/./,$!d' "$changes_file")"
  else
    changes="$(cliff_changes "$tag" "$prev")"
  fi

  {
    if [[ "$prerelease" == true ]]; then
      echo "> This is a prerelease for testing. Images are tagged \`$v\` only (not \`latest\`)."
      echo
    fi
    echo "## Install"
    echo
    echo "- **Server with Docker:** \`ghcr.io/<owner>/otomo-server:$v\` (images below) with \`deploy/docker-compose.yml\`;" \
      "see $(link 'deploy/README.md' deploy/README.md)."
    echo "- **Server on bare metal:** the \`otomo-server-$v-<runtime>\` archive for your system; unpack it and run" \
      "\`otomo-server\` (\`.exe\` on Windows), which needs no .NET installation."
    local apps="the Linux AppImage"
    [[ "$android" == false ]] || apps="the Linux AppImage and the Android APK"
    echo "- **Apps:** $apps; $(link 'Installing the otomo apps' docs/guides/installing-apps.md)" \
      "says what to install and what an unsigned or debug-key package shows. An AppImage from an earlier release" \
      "offers this one itself (Settings → This device → Updates)."
    echo "- **Check a download:** put \`SHA256SUMS\` next to it and run \`sha256sum -c SHA256SUMS --ignore-missing\`."
    echo
    echo "## Images"
    echo
    if [[ -n "$images" && -s "$images" ]]; then
      echo "| Image | Digest |"
      echo "|---|---|"
      local ref digest
      while read -r ref digest; do
        [[ -n "$ref" ]] || continue
        [[ "$digest" =~ ^sha256:[0-9a-f]{64}$ ]] || die "not a digest for $ref: $digest"
        echo "| \`$ref\` | \`$digest\` |"
      done < "$images"
      echo
      echo "Pull by digest to get exactly these images: \`docker pull <image>@<digest>\`."
    else
      echo "No images (a dry run)."
    fi
    echo
    if [[ -n "$assets" ]]; then
      echo "## Files"
      echo
      local f
      # SHA256SUMS last: it covers every file above it.
      while IFS= read -r f; do [[ "$f" == SHA256SUMS ]] || asset_line "$f"; done < <(cd "$assets" && LC_ALL=C ls -A)
      asset_line SHA256SUMS
      echo
      if [[ "$android" == true ]]; then
        echo "Windows, macOS and iOS app packages are not part of this release yet."
      else
        echo "Windows, macOS, Android and iOS app packages are not part of this release yet."
      fi
      echo
    fi
    if [[ -n "$prev" ]]; then echo "## Changes since $prev"; else echo "## Changes"; fi
    echo
    # The markers bound what the server update notice shows as this release's notes (spec 25 §6.1); GitHub hides them.
    echo "<!-- otomo:changes -->"
    printf '%s\n' "$changes"
    echo "<!-- /otomo:changes -->"
  } > "${out:-/dev/stdout}"
  [[ -z "$out" ]] || echo "$out"
}

# --- CI for the release commit (D51) --------------------------------------------------------------------------------
cmd_check_ci() {
  local repository="" commit="" wait=60 positional=()
  while (( $# > 0 )); do
    case "$1" in
      --wait-minutes) shift; wait="${1:?--wait-minutes needs a number}" ;;
      -*) die "unknown option: $1" ;;
      *) positional+=("$1") ;;
    esac
    shift
  done
  (( ${#positional[@]} == 2 )) || usage
  repository="${positional[0]}"; commit="${positional[1]}"
  [[ "$repository" =~ ^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$ ]] || die "not a repository: $repository"
  [[ "$commit" =~ ^[0-9a-f]{40}$ ]] || die "not a commit SHA: $commit"
  [[ "$wait" =~ ^[0-9]+$ ]] || die "not a number of minutes: $wait"
  local interval="${OTOMO_CI_POLL_SECONDS:-60}" deadline runs
  deadline=$(( $(date +%s) + wait * 60 ))
  while true; do
    # One line per run: event, status, conclusion, URL. Only runs of this commit from a push or a manual start.
    runs="$(gh api "repos/$repository/actions/workflows/ci.yml/runs?head_sha=$commit&per_page=100" \
      --jq '.workflow_runs[] | select(.event == "push" or .event == "workflow_dispatch")
            | "\(.event) \(.status) \(.conclusion // "-") \(.html_url)"')" || die "could not list the CI runs"
    if grep -q '^[a-z_]* completed success ' <<<"$runs"; then
      echo "CI passed for ${commit::12}: $(grep -m1 '^[a-z_]* completed success ' <<<"$runs" | cut -d' ' -f4)"
      return 0
    fi
    if grep -qE '^[a-z_]+ (queued|in_progress|waiting|requested|pending) ' <<<"$runs" && (( $(date +%s) < deadline )); then
      echo "CI for ${commit::12} is still running; checking again in ${interval}s"
      sleep "$interval"
      continue
    fi
    [[ -z "$runs" ]] || printf 'CI runs for %s:\n%s\n' "${commit::12}" "$runs" >&2
    die "CI has not passed for ${commit::12}. Run CI on this commit (Actions → CI → Run workflow, on the tag) and run the release again."
  done
}

# --- Dry run ---------------------------------------------------------------------------------------------------------
cmd_dry_run() {
  local tag="" out="$ROOT/artifacts/release" android=1 appimage=1 sbom=1
  while (( $# > 0 )); do
    case "$1" in
      --tag) shift; tag="${1:?--tag needs a value}" ;;
      --out) shift; out="${1:?--out needs a folder}" ;;
      --skip-android) android=0 ;;
      --skip-appimage) appimage=0 ;;
      --skip-sbom) sbom=0 ;;
      *) die "unknown option: $1" ;;
    esac
    shift
  done
  [[ -n "$tag" ]] || tag="v$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/Directory.Build.props")"
  local v commit
  v="$(cmd_version "$tag" | sed -n 's/^version=//p')"
  commit="$(git -C "$ROOT" rev-parse HEAD)"
  mkdir -p "$out"
  out="$(cd "$out" && pwd)"
  rm -rf "$out/assets" "$out/build"
  mkdir -p "$out/assets" "$out/build"
  echo "Dry run of $tag ($v, commit ${commit::12}) into $out"
  # The tools first, so a missing one stops the run before the builds.
  tool git-cliff >/dev/null
  (( ! sbom )) || tool syft >/dev/null
  # The changes first too: the AppImage carries them (DiffLog with OPENAI_API_KEY, git-cliff without).
  cmd_changes "$tag" --out "$out/changes.md" >/dev/null

  echo "Building the SPA"
  npm --prefix "$ROOT/web" run build >/dev/null
  # The checkout's files keep their version (release.yml runs set-version in its own checkout); -p:Version is enough.
  cmd_server linux-x64 --version "$v" --spa "$ROOT/web/build" --commit "$commit" --out "$out"

  if (( appimage )); then
    # The AppImage bundles the server from its archive, as release.yml does (the archive keeps the file modes).
    local unpacked="$out/build/server-from-archive"
    mkdir -p "$unpacked"
    tar -xzf "$out/assets/otomo-server-$v-linux-x64.tar.gz" -C "$unpacked"
    "$ROOT/scripts/publish-desktop.sh" linux-x64 "-p:Version=$v" "-p:SourceRevisionId=$commit" \
      "-p:OtomoSpaPrebuiltDir=$ROOT/web/build" "-p:OtomoServerPrebuiltDir=$unpacked/otomo-server-$v-linux-x64"
    "$ROOT/scripts/package-linux.sh" linux-x64 --out "$out/assets" --release-notes "$out/changes.md"
  fi
  if (( android )); then
    env -u ANDROID_KEYSTORE_BASE64 -u ANDROID_KEYSTORE_PASSWORD -u ANDROID_KEY_ALIAS -u ANDROID_KEY_PASSWORD \
      "$ROOT/scripts/package-android.sh" --version "$v" --out "$out/assets" -- "-p:OtomoSpaPrebuiltDir=$ROOT/web/build"
  fi
  if (( sbom )); then
    cmd_sbom "$out/build/server-linux-x64" "$out/assets/otomo-server-$v-linux-x64.spdx.json"
    (( ! appimage )) || cmd_sbom "$ROOT/artifacts/desktop/linux-x64" "$out/assets/otomo-$v-x86_64.AppImage.spdx.json"
  fi
  cmd_sums "$out/assets"
  (cd "$out/assets" && sha256sum -c SHA256SUMS)
  cmd_notes "$tag" --assets "$out/assets" --changes "$out/changes.md" --out "$out/release-notes.md"
  echo "Dry run done: $out/assets, $out/release-notes.md"
}

(( $# >= 1 )) || usage
command="$1"
shift
case "$command" in
  version) cmd_version "$@" ;;
  set-version) cmd_set_version "$@" ;;
  server) cmd_server "$@" ;;
  archive) cmd_archive "$@" ;;
  smoke-test) cmd_smoke_test "$@" ;;
  sbom) cmd_sbom "$@" ;;
  sums) cmd_sums "$@" ;;
  changes) cmd_changes "$@" ;;
  notes) cmd_notes "$@" ;;
  check-ci) cmd_check_ci "$@" ;;
  dry-run) cmd_dry_run "$@" ;;
  --fetch-tools) fetch_tools "$@" ;;
  -h|--help) usage ;;
  *) echo "unknown command: $command" >&2; usage ;;
esac
