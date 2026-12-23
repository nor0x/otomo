#!/usr/bin/env bash
# Tests scripts/release.sh (spec 22 DP-06, D51, D52) without the large builds: release tags and image tags,
# set-version on copies of the version files, server archives (names, layout, modes, reproducibility), the smoke test
# against a stand-in server (with the SPA beside it, D53), SHA256SUMS, SBOMs, the pinned tools' checks, the CI check against a stand-in gh, and release
# notes and their changes (git-cliff, or a stand-in DiffLog, D84) rendered from throwaway git repositories.
# Also scripts/push-image.sh against a stand-in docker.
# The real builds are the dry run: scripts/release.sh dry-run.
#
# Usage: scripts/test-release.sh [--keep]
#   --keep  keep the work folder
# Needs: the pinned tools (scripts/release.sh --fetch-tools syft git-cliff), git, npm, python3, curl, unzip, jq.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RELEASE="$ROOT/scripts/release.sh"
KEEP=0
while (( $# > 0 )); do
  case "$1" in
    --keep) KEEP=1 ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

WORK="$(umask 077 && mktemp -d "${TMPDIR:-/tmp}/otomo-release-test.XXXXXX")"
PASSED=0
FAILED=0
SERVER_PID=""
cleanup() {
  local status=$?
  [[ -z "$SERVER_PID" ]] || kill "$SERVER_PID" 2>/dev/null || true
  if [[ $status == 0 && $KEEP == 0 ]]; then rm -rf "$WORK"; else echo "work folder: $WORK" >&2; fi
  exit "$status"
}
trap cleanup EXIT INT TERM

check() {
  local name="$1"
  shift
  if "$@" >>"$WORK/checks.log" 2>&1; then
    PASSED=$((PASSED + 1)); echo "ok   $name"
  else
    FAILED=$((FAILED + 1)); echo "FAIL $name"
  fi
}
fails() { ! "$@"; }
contains() { [[ "$1" == *"$2"* ]] || { printf 'expected to find %s in:\n%s\n' "$2" "$1"; return 1; }; }
lacks() { [[ "$1" != *"$2"* ]] || { printf 'expected not to find %s in:\n%s\n' "$2" "$1"; return 1; }; }

# --- Release tags (D46) ----------------------------------------------------------------------------------------------
version_is() {
  local tag="$1" expected="$2" out
  out="$("$RELEASE" version "$tag")"
  [[ "$out" == "$expected" ]] || { printf '%s →\n%s\nexpected\n%s\n' "$tag" "$out" "$expected"; return 1; }
}
check "v0.1.0 → 0.1.0, a release with tags 0.1.0 0.1 latest" version_is v0.1.0 \
  $'version=0.1.0\nprerelease=false\nmajor_minor=0.1\nimage_tags=0.1.0 0.1 latest'
check "v1.2.3-rc.4 → a prerelease tagged 1.2.3-rc.4 only" version_is v1.2.3-rc.4 \
  $'version=1.2.3-rc.4\nprerelease=true\nmajor_minor=1.2\nimage_tags=1.2.3-rc.4'
check "v999.99.99-beta-x.98 → the largest numbers" version_is v999.99.99-beta-x.98 \
  $'version=999.99.99-beta-x.98\nprerelease=true\nmajor_minor=999.99\nimage_tags=999.99.99-beta-x.98'
for bad in 0.1.0 v0.1 v0.1.0.1 v01.0.0 v0.01.0 v1.100.0 v1000.0.0 v0.1.0-rc v0.1.0-rc.99 v0.1.0-rc.01 \
  v0.1.0-rc.1.2 v0.1.0+abc 'v0.1.0 ' v0.1.0-ünï.1; do
  check "refuses the tag '$bad'" fails "$RELEASE" version "$bad"
done

# --- set-version (spec 22 §5.4) --------------------------------------------------------------------------------------
COPY="$WORK/checkout"
mkdir -p "$COPY/web"
cp "$ROOT/Directory.Build.props" "$COPY/"
cp "$ROOT/web/package.json" "$ROOT/web/package-lock.json" "$COPY/web/"
check "set-version 1.2.3-rc.4 on a copy" "$RELEASE" set-version 1.2.3-rc.4 --root "$COPY"
check "Directory.Build.props has <Version>1.2.3-rc.4</Version>" grep -q '<Version>1.2.3-rc.4</Version>' "$COPY/Directory.Build.props"
check "web/package.json has version 1.2.3-rc.4" bash -c "[[ \"\$(jq -r .version '$COPY/web/package.json')\" == 1.2.3-rc.4 ]]"
check "web/package-lock.json's two root entries have it" \
  bash -c "[[ \"\$(jq -r '.version + \" \" + .packages[\"\"].version' '$COPY/web/package-lock.json')\" == '1.2.3-rc.4 1.2.3-rc.4' ]]"
check "only the version lines changed (1 + 1 + 2)" bash -c "
  [[ \$(diff '$ROOT/Directory.Build.props' '$COPY/Directory.Build.props' | grep -c '^>') == 1 &&
     \$(diff '$ROOT/web/package.json' '$COPY/web/package.json' | grep -c '^>') == 1 &&
     \$(diff '$ROOT/web/package-lock.json' '$COPY/web/package-lock.json' | grep -c '^>') == 2 ]]"
cp -a "$COPY" "$WORK/checkout-before"
check "set-version refuses a version of another form" fails "$RELEASE" set-version 1.2 --root "$COPY"
check "and changes nothing" diff -r "$WORK/checkout-before" "$COPY"
check "the repository's own files were not touched" git -C "$ROOT" diff --quiet -- Directory.Build.props web/package.json web/package-lock.json

# --- Server archives (D40) -------------------------------------------------------------------------------------------
FAKE="$WORK/server"
mkdir -p "$FAKE/sub"
printf '#!/bin/sh\necho server\n' > "$FAKE/otomo-server"
chmod 755 "$FAKE/otomo-server"
printf 'lib' > "$FAKE/libxberg_ffi.so" && chmod 644 "$FAKE/libxberg_ffi.so"
printf '{}' > "$FAKE/appsettings.json"
printf 'private' > "$FAKE/sub/key" && chmod 600 "$FAKE/sub/key"
chmod 750 "$FAKE/sub"
OUT="$WORK/assets"
export SOURCE_DATE_EPOCH=1765843200
check "archive linux-x64" "$RELEASE" archive linux-x64 "$FAKE" 1.2.3-rc.4 --out "$OUT"
TGZ="$OUT/otomo-server-1.2.3-rc.4-linux-x64.tar.gz"
check "named otomo-server-<version>-<rid>.tar.gz" test -f "$TGZ"
check "everything under one top folder otomo-server-<version>-<rid>/, sorted" bash -c "
  [[ \"\$(tar -tzf '$TGZ' | tr '\n' ' ')\" == 'otomo-server-1.2.3-rc.4-linux-x64/ otomo-server-1.2.3-rc.4-linux-x64/appsettings.json otomo-server-1.2.3-rc.4-linux-x64/libxberg_ffi.so otomo-server-1.2.3-rc.4-linux-x64/otomo-server otomo-server-1.2.3-rc.4-linux-x64/sub/ otomo-server-1.2.3-rc.4-linux-x64/sub/key ' ]]"
mkdir -p "$WORK/unpacked"
tar -xzf "$TGZ" -C "$WORK/unpacked"
check "the files and their modes come back as they were" bash -c "
  diff -r '$FAKE' '$WORK/unpacked/otomo-server-1.2.3-rc.4-linux-x64' &&
  diff <(cd '$FAKE' && find . -mindepth 1 -printf '%m %y %p\n' | sort) \
       <(cd '$WORK/unpacked/otomo-server-1.2.3-rc.4-linux-x64' && find . -mindepth 1 -printf '%m %y %p\n' | sort)"
check "owner root, the commit's time" bash -c "
  tar --numeric-owner -tvzf '$TGZ' | awk '{print \$2}' | sort -u | grep -qx '0/0' &&
  [[ \"\$(TZ=UTC tar --numeric-owner -tvzf '$TGZ' --full-time | awk '{print \$4\" \"\$5}' | sort -u)\" == '2025-12-16 00:00:00' ]]"
sum1="$(sha256sum "$TGZ" | cut -d' ' -f1)"
touch "$FAKE/otomo-server"
"$RELEASE" archive linux-x64 "$FAKE" 1.2.3-rc.4 --out "$OUT" >/dev/null
check "the same folder gives the same bytes (file times do not matter)" \
  bash -c "[[ \"\$(sha256sum '$TGZ' | cut -d' ' -f1)\" == '$sum1' ]]"

WIN="$WORK/server-win"
mkdir -p "$WIN/sub"
printf 'MZ' > "$WIN/otomo-server.exe"
printf '{}' > "$WIN/appsettings.json"
printf 'x' > "$WIN/sub/a.dll"
check "archive win-x64" "$RELEASE" archive win-x64 "$WIN" 0.1.0 --out "$OUT"
ZIP="$OUT/otomo-server-0.1.0-win-x64.zip"
check "named otomo-server-<version>-win-x64.zip, under one top folder" bash -c "
  [[ \"\$(unzip -Z1 '$ZIP' | tr '\n' ' ')\" == 'otomo-server-0.1.0-win-x64/ otomo-server-0.1.0-win-x64/appsettings.json otomo-server-0.1.0-win-x64/otomo-server.exe otomo-server-0.1.0-win-x64/sub/ otomo-server-0.1.0-win-x64/sub/a.dll ' ]]"
check "the zip is intact" unzip -tq "$ZIP"
check "refuses a folder without the server for its runtime ID" fails "$RELEASE" archive win-x64 "$FAKE" 0.1.0 --out "$WORK/x"
check "refuses a runtime ID that is not released" fails "$RELEASE" archive win-arm64 "$WIN" 0.1.0 --out "$WORK/x"
cp -a "$FAKE" "$WORK/server-link" && ln -s appsettings.json "$WORK/server-link/link.json"
check "refuses a folder with a symbolic link" fails "$RELEASE" archive linux-x64 "$WORK/server-link" 0.1.0 --out "$WORK/x"
cp -a "$FAKE" "$WORK/server-noexec" && chmod 644 "$WORK/server-noexec/otomo-server"
check "refuses an otomo-server that is not executable" fails "$RELEASE" archive linux-x64 "$WORK/server-noexec" 0.1.0 --out "$WORK/x"
unset SOURCE_DATE_EPOCH

# --- Smoke test against a stand-in server ----------------------------------------------------------------------------
# It answers like otomo-server: /health/ready, and /api/meta with the version it is given (as M.m.p, D46).
# With serve_spa=1 it serves wwwroot/index.html beside it at / and client routes, as a server archive does (D53).
stand_in() {
  local dir="$1" version="$2" ready="${3:-1}" serve_spa="${4:-1}"
  mkdir -p "$dir/wwwroot"
  printf '<!doctype html><title>otomo stand-in</title>\n' > "$dir/wwwroot/index.html"
  cat > "$dir/otomo-server" <<EOF
#!/usr/bin/env python3
import http.server, os, sys
url = os.environ["OTOMO__URLS"]
assert os.environ["OTOMO__SANDBOX__PROVIDER"] == "None" and os.path.isdir(os.environ["OTOMO__DATADIR"])
if not $ready: sys.exit(3)
host, port = url.split("//")[1].split(":")
index = open(os.path.join(os.path.dirname(os.path.abspath(__file__)), "wwwroot", "index.html"), "rb").read()
class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a): pass
    def do_GET(self):
        body = {"/health/ready": b"Healthy", "/api/meta": b'{"serverVersion":"$version","apiVersion":1}'}.get(self.path)
        if body is None and $serve_spa and not self.path.startswith("/api"): body = index
        self.send_response(200 if body else 404); self.end_headers(); self.wfile.write(body or b"")
http.server.HTTPServer((host, int(port)), H).serve_forever()
EOF
  chmod 755 "$dir/otomo-server"
}
stand_in "$WORK/stand-in" 1.2.3
check "smoke test passes against a server of the right version (prerelease label not reported)" \
  "$RELEASE" smoke-test "$WORK/stand-in" 1.2.3-rc.4
check "fails when /api/meta reports another version" fails "$RELEASE" smoke-test "$WORK/stand-in" 1.2.4
stand_in "$WORK/stand-in-dead" 1.2.3 0
check "fails when the server exits before it is ready" fails "$RELEASE" smoke-test "$WORK/stand-in-dead" 1.2.3
stand_in "$WORK/stand-in-no-ui" 1.2.3 1 0
check "fails when the server does not serve its SPA at / (D53)" fails "$RELEASE" smoke-test "$WORK/stand-in-no-ui" 1.2.3
cp -a "$WORK/stand-in" "$WORK/stand-in-no-spa" && rm -rf "$WORK/stand-in-no-spa/wwwroot"
check "refuses a server folder without wwwroot/index.html" fails "$RELEASE" smoke-test "$WORK/stand-in-no-spa" 1.2.3
check "leaves no data folder behind" bash -c "! compgen -G '${TMPDIR:-/tmp}/otomo-smoke.*' >/dev/null"
mkdir -p "$WORK/not-a-spa"
check "server needs --spa" fails "$RELEASE" server linux-x64 --version 0.1.0 --out "$WORK/x"
check "server refuses a --spa folder without index.html, before it builds" \
  fails "$RELEASE" server linux-x64 --version 0.1.0 --spa "$WORK/not-a-spa" --out "$WORK/x"

# --- SHA256SUMS ------------------------------------------------------------------------------------------------------
SUMS="$WORK/sums"
mkdir -p "$SUMS"
printf 'a' > "$SUMS/otomo-0.1.0-x86_64.AppImage"
printf 'b' > "$SUMS/otomo-server-0.1.0-linux-x64.tar.gz"
printf 'c' > "$SUMS/otomo-server-0.1.0-linux-x64.spdx.json"
check "sums writes SHA256SUMS" "$RELEASE" sums "$SUMS"
check "one line per asset, in sha256sum format, without itself" bash -c "
  [[ \$(wc -l < '$SUMS/SHA256SUMS') == 3 ]] && ! grep -q ' SHA256SUMS\$' '$SUMS/SHA256SUMS' &&
  grep -qx 'ca978112ca1bbdcafac231b39a23dc4da786eff8147c4e72b9807785afee48bb  otomo-0.1.0-x86_64.AppImage' '$SUMS/SHA256SUMS'"
check "sha256sum -c accepts it" bash -c "cd '$SUMS' && sha256sum -c --quiet SHA256SUMS"
check "and --ignore-missing checks a single download" bash -c "
  mkdir -p '$WORK/download' && cp '$SUMS/SHA256SUMS' '$SUMS/otomo-0.1.0-x86_64.AppImage' '$WORK/download/' &&
  cd '$WORK/download' && sha256sum -c --ignore-missing SHA256SUMS | grep -qx 'otomo-0.1.0-x86_64.AppImage: OK'"
check "a changed file fails the check" bash -c "cd '$WORK/download' && printf x >> otomo-0.1.0-x86_64.AppImage && ! sha256sum -c --ignore-missing --quiet SHA256SUMS"
check "running sums again gives the same file" bash -c "
  before=\$(cat '$SUMS/SHA256SUMS') && '$RELEASE' sums '$SUMS' >/dev/null && [[ \"\$(cat '$SUMS/SHA256SUMS')\" == \"\$before\" ]]"
mkdir -p "$WORK/sums-dir/sub" && printf a > "$WORK/sums-dir/a"
check "refuses a folder inside the assets" fails "$RELEASE" sums "$WORK/sums-dir"
mkdir -p "$WORK/sums-name" && printf a > "$WORK/sums-name/a b.txt"
check "refuses an asset name with a space" fails "$RELEASE" sums "$WORK/sums-name"

# --- SBOMs -----------------------------------------------------------------------------------------------------------
mkdir -p "$WORK/sbom-src"
cat > "$WORK/sbom-src/otomo-server.deps.json" <<'EOF'
{"runtimeTarget":{"name":".NETCoreApp,Version=v11.0/linux-x64"},
 "targets":{".NETCoreApp,Version=v11.0/linux-x64":{"otomo-server/1.2.3":{"dependencies":{"Serilog":"4.3.0"},"runtime":{"otomo-server.dll":{}}},"Serilog/4.3.0":{"runtime":{"lib/net9.0/Serilog.dll":{}}}}},
 "libraries":{"otomo-server/1.2.3":{"type":"project","serviceable":false,"sha512":""},"Serilog/4.3.0":{"type":"package","serviceable":true,"sha512":"sha512-x","path":"serilog/4.3.0"}}}
EOF
check "sbom writes SPDX JSON named after the asset" "$RELEASE" sbom "$WORK/sbom-src" "$WORK/sbom/otomo-server-1.2.3-linux-x64.spdx.json"
check "with the SPDX version, the name and the .NET packages" bash -c "
  f='$WORK/sbom/otomo-server-1.2.3-linux-x64.spdx.json'
  [[ \"\$(jq -r .spdxVersion \"\$f\")\" == SPDX-2.* ]] &&
  [[ \"\$(jq -r .name \"\$f\")\" == otomo-server-1.2.3-linux-x64 ]] &&
  jq -e '.packages[] | select(.name == \"Serilog\" and .versionInfo == \"4.3.0\")' \"\$f\" >/dev/null"
check "and no path of this machine" bash -c "! grep -qF '$WORK' '$WORK/sbom/otomo-server-1.2.3-linux-x64.spdx.json'"

# --- Pinned tools ----------------------------------------------------------------------------------------------------
TOOLS="${OTOMO_TOOLS_DIR:-$ROOT/artifacts/tools}"
mkdir -p "$WORK/tools"
cp "$TOOLS"/git-cliff-*.tar.gz "$WORK/tools/"
check "a pinned tool is unpacked from its checked archive" \
  env OTOMO_TOOLS_DIR="$WORK/tools" "$RELEASE" notes v9.9.9 --out "$WORK/notes-tools.md"
printf 'x' >> "$WORK/tools/"git-cliff-*.tar.gz
check "a tool archive that does not match its SHA-256 is refused, also once unpacked" \
  fails env OTOMO_TOOLS_DIR="$WORK/tools" "$RELEASE" notes v9.9.9 --out "$WORK/notes-bad.md"

# --- CI check (D51) -------------------------------------------------------------------------------------------------
# A stand-in gh: each call answers with the next fixture (the last one repeats), filtered by the real jq expression.
GH="$WORK/gh"
mkdir -p "$GH/bin"
cat > "$GH/bin/gh" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
[[ "$1" == api && "$3" == --jq ]] || exit 9
printf '%s\n' "$2" >> "$GH_STUB/calls"
n=$(( $(wc -l < "$GH_STUB/calls") ))
fixture="$GH_STUB/run-$n.json"
[[ -f "$fixture" ]] || fixture="$(ls "$GH_STUB"/run-*.json | sort -V | tail -n 1)"
jq -r "$4" "$fixture"
STUB
chmod 755 "$GH/bin/gh"
SHA=0123456789abcdef0123456789abcdef01234567
run_json() { # event status conclusion, repeated
  local out='{"total_count":0,"workflow_runs":[' sep='' conclusion
  while (( $# >= 3 )); do
    if [[ $3 == null ]]; then conclusion=null; else conclusion="\"$3\""; fi
    out+="$sep{\"event\":\"$1\",\"status\":\"$2\",\"conclusion\":$conclusion,\"html_url\":\"https://example.invalid/runs/$1\"}"
    sep=,
    shift 3
  done
  echo "$out]}"
}
ci_case() { # the answers to the first, second, … call
  rm -rf "$GH/case" && mkdir -p "$GH/case"
  local i=1 f
  for f in "$@"; do printf '%s\n' "$f" > "$GH/case/run-$i.json"; i=$((i + 1)); done
}
check_ci() { env PATH="$GH/bin:$PATH" GH_STUB="$GH/case" OTOMO_CI_POLL_SECONDS=0 "$RELEASE" check-ci example/otomo "$@"; }
ci_case "$(run_json pull_request completed failure push completed success)"
check "check-ci passes with a successful push run" check_ci "$SHA"
check "and asks for this commit's runs of ci.yml" \
  grep -qF "repos/example/otomo/actions/workflows/ci.yml/runs?head_sha=$SHA&" "$GH/case/calls"
ci_case "$(run_json workflow_dispatch completed success)"
check "passes with a successful manual run" check_ci "$SHA"
ci_case "$(run_json pull_request completed success)"
check "a successful pull-request run does not count" fails check_ci "$SHA"
ci_case "$(run_json push completed failure)"
check "fails when the push run failed" fails check_ci "$SHA"
ci_case "$(run_json)"
check "fails when CI never ran for the commit" fails check_ci "$SHA"
ci_case "$(run_json push queued null)" "$(run_json push in_progress null)" "$(run_json push completed success)"
check "waits while CI is queued or running, then passes" check_ci "$SHA" --wait-minutes 5
check "after asking three times" bash -c "[[ \$(wc -l < '$GH/case/calls') == 3 ]]"
ci_case "$(run_json push in_progress null)"
check "stops waiting after --wait-minutes" fails check_ci "$SHA" --wait-minutes 0
check "refuses something that is not a commit SHA" fails check_ci main

# --- Release notes from Conventional Commits -------------------------------------------------------------------------
# A throwaway repository with this script and cliff.toml; commits with fixed authors and dates.
REPO="$WORK/repo"
mkdir -p "$REPO/scripts"
git -C "$REPO" init -q -b main
cp "$RELEASE" "$REPO/scripts/release.sh"
cp "$ROOT/scripts/release-notes-prompt.txt" "$REPO/scripts/"
cp "$ROOT/cliff.toml" "$REPO/"
gitc() { GIT_AUTHOR_DATE="2026-01-0$1T12:00:00Z" GIT_COMMITTER_DATE="2026-01-0$1T12:00:00Z" \
  git -C "$REPO" -c user.name=test -c user.email=test@example.invalid -c commit.gpgsign=false -c tag.gpgsign=false "${@:2}"; }
commit() { local day="$1"; shift; gitc "$day" commit -q --allow-empty "$@"; }
gitc 1 add -A && gitc 1 commit -q -m 'chore: start'
commit 1 -m 'feat(web): first feature' -m 'Implements XX-01'
commit 1 -m 'fix: first fix'
commit 1 -m 'an unconventional message'
commit 1 -m 'docs(specs): first docs'
commit 1 -m 'ci: a pipeline change'
gitc 2 tag -a v0.1.0 -m v0.1.0
commit 3 -m 'feat(runtime): second feature'
commit 3 -m 'refactor(server): tidy up'
gitc 4 tag -a v0.2.0-rc.1 -m v0.2.0-rc.1
commit 5 -m 'fix(app): fix after the prerelease'
commit 5 -m 'feat(api)!: drop the old endpoint' -m 'BREAKING CHANGE: /api/old is gone'
commit 5 -m 'test: more tests'
NOTES="$REPO/scripts/release.sh"
export OTOMO_TOOLS_DIR="$TOOLS"
release_notes="$("$NOTES" notes v0.2.0 --repository example/otomo)"
check "a release: changes since the previous release, prereleases folded in" contains "$release_notes" "## Changes since v0.1.0"
check "with the commits since then, grouped" bash -c '
  contains() { [[ "$1" == *"$2"* ]] || { echo "missing: $2"; return 1; }; }
  contains "$1" "### Features" && contains "$1" "**runtime:** Second feature" && contains "$1" "### Fixes" &&
  contains "$1" "**app:** Fix after the prerelease" && contains "$1" "### Other" && contains "$1" "**server:** Tidy up"' _ "$release_notes"
check "a breaking change is marked" contains "$release_notes" "**api:** Drop the old endpoint (**breaking**: /api/old is gone)"
check "commits of the previous release are not repeated" lacks "$release_notes" "First feature"
check "ci, chore, test and unconventional commits are left out" bash -c '
  for s in "more tests" "pipeline" "start" "unconventional"; do [[ "$1" != *"$s"* ]] || { echo "found: $s"; exit 1; }; done' _ "$release_notes"
check "commit bodies stay out" lacks "$release_notes" "Implements"
check "the install guide is linked at the tag" contains "$release_notes" \
  "[Installing the otomo apps](https://github.com/example/otomo/blob/v0.2.0/docs/guides/installing-apps.md)"
check "the commits are named by their short hash" \
  bash -c '[[ "$1" =~ Second\ feature\ \([0-9a-f]{7}\) ]]' _ "$release_notes"
pre_notes="$("$NOTES" notes v0.2.0-rc.2)"
check "a prerelease: changes since the previous tag of either kind" contains "$pre_notes" "## Changes since v0.2.0-rc.1"
check "only the commits since that prerelease" bash -c '[[ "$1" == *"Fix after the prerelease"* && "$1" != *"Second feature"* ]]' _ "$pre_notes"
check "and says it is a prerelease without latest" contains "$pre_notes" "Images are tagged \`0.2.0-rc.2\` only"
check "an existing tag that is not HEAD is refused" fails "$NOTES" notes v0.1.0
gitc 5 tag -a v0.2.0 -m v0.2.0
check "an existing tag at HEAD renders the same notes as before it existed" \
  bash -c '[[ "$("$1" notes v0.2.0 --repository example/otomo)" == "$2" ]]' _ "$NOTES" "$release_notes"

FIRST="$WORK/first"
mkdir -p "$FIRST/scripts"
git -C "$FIRST" init -q -b main
cp "$RELEASE" "$FIRST/scripts/release.sh" && cp "$ROOT/cliff.toml" "$FIRST/"
git -C "$FIRST" -c user.name=test -c user.email=test@example.invalid -c commit.gpgsign=false add -A
git -C "$FIRST" -c user.name=test -c user.email=test@example.invalid -c commit.gpgsign=false commit -q -m 'feat: the very first'
first_notes="$("$FIRST/scripts/release.sh" notes v0.1.0)"
check "the first release lists every change" bash -c '[[ "$1" == *"## Changes"$'"'"'\n'"'"'* && "$1" == *"The very first"* && "$1" != *"since"* ]]' _ "$first_notes"
check "without a repository, links are paths" contains "$first_notes" "Installing the otomo apps (\`docs/guides/installing-apps.md\`)"
check "without images, the notes say so" contains "$first_notes" "No images (a dry run)."

digest="sha256:$(printf '%064d' 7)"
printf 'ghcr.io/example/otomo-server:0.2.0 %s\nghcr.io/example/otomo-sandbox-full:0.2.0 %s\n' "$digest" "$digest" > "$WORK/images.txt"
mkdir -p "$WORK/notes-assets"
for f in otomo-0.2.0-android-debugkey.apk otomo-0.2.0-x86_64.AppImage otomo-server-0.2.0-win-x64.zip \
  releases.linux-x64.json io.otomo.app-0.2.0-linux-x64-full.nupkg SHA256SUMS; do
  printf x > "$WORK/notes-assets/$f"
done
full_notes="$("$NOTES" notes v0.2.0 --images "$WORK/images.txt" --assets "$WORK/notes-assets")"
check "images are listed with their digests" contains "$full_notes" "| \`ghcr.io/example/otomo-server:0.2.0\` | \`$digest\` |"
check "every file is listed, the debug-key APK as such" bash -c '
  [[ "$1" == *"otomo-0.2.0-android-debugkey.apk\`: the Android app, signed with a build machine'"'"'s debug key"* &&
     "$1" == *"otomo-server-0.2.0-win-x64.zip\`: the server for Windows x64"* && "$1" == *"\`SHA256SUMS\`: SHA-256"* ]]' _ "$full_notes"
check "the update feed and its package are described" bash -c '
  [[ "$1" == *"releases.linux-x64.json\`: the update feed"* && "$1" == *"io.otomo.app-0.2.0-linux-x64-full.nupkg\`: the desktop app as its update"* ]]' _ "$full_notes"
check "and the packages not built yet are named" contains "$full_notes" "Windows, macOS and iOS app packages are not part of this release yet."
check "with the APK, the apps line names it" contains "$full_notes" "the Linux AppImage and the Android APK;"
mkdir -p "$WORK/notes-desktop"
for f in otomo-0.2.0-x86_64.AppImage otomo-server-0.2.0-win-x64.zip SHA256SUMS; do printf x > "$WORK/notes-desktop/$f"; done
desktop_notes="$("$NOTES" notes v0.2.0 --images "$WORK/images.txt" --assets "$WORK/notes-desktop")"
check "without the APK (D78), the apps line names only the AppImage" bash -c '
  [[ "$1" == *"**Apps:** the Linux AppImage;"* && "$1" != *"Android APK"* ]]' _ "$desktop_notes"
check "and Android is among the packages not built yet" contains "$desktop_notes" \
  "Windows, macOS, Android and iOS app packages are not part of this release yet."
printf 'ghcr.io/example/otomo-server:0.2.0 latest\n' > "$WORK/images-bad.txt"
check "an image without a digest is refused" fails "$NOTES" notes v0.2.0 --images "$WORK/images-bad.txt" --out "$WORK/bad.md"
check "the changes stand between the markers the server reads" bash -c '
  [[ "$1" == *$'"'"'\n<!-- otomo:changes -->\n### Features'"'"'* && "$1" == *$'"'"'<!-- /otomo:changes -->'"'"' ]]' _ "$release_notes"

# --- Changes from DiffLog (D84) --------------------------------------------------------------------------------------
# A stand-in DiffLog: records its arguments, says whether it saw the key, and writes $DIFFLOG_STUB_OUT to --output.
STUB="$WORK/difflog-stub"
cat > "$STUB" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
printf '%s\n' "$*" > "$DIFFLOG_STUB_ARGS"
[[ -n "${OPENAI_API_KEY:-}" ]] && echo "key seen" >> "$DIFFLOG_STUB_ARGS"
[[ "${DIFFLOG_STUB_FAIL:-}" != 1 ]] || exit 3
out=""
while (( $# > 0 )); do [[ "$1" != --output ]] || out="$2"; shift; done
printf '%s' "$DIFFLOG_STUB_OUT" > "$out"
STUB
chmod 755 "$STUB"
export DIFFLOG_STUB_ARGS="$WORK/difflog-args"
export DIFFLOG_STUB_OUT=$'\n# Release notes\n\n## ✨ Features\n\n- Second feature (abc1234)\n\n```sh\n# a comment\n```\n'
cliff_only="$(env -u OPENAI_API_KEY OTOMO_DIFFLOG="$STUB" "$NOTES" changes v0.2.0 2>/dev/null)"
check "without a key the changes are git-cliff's" bash -c '
  [[ "$1" == "### Features"* && "$1" == *"**app:** Fix after the prerelease"* ]]' _ "$cliff_only"
check "and DiffLog is not asked" bash -c '[[ ! -e "$1" ]]' _ "$DIFFLOG_STUB_ARGS"
from_difflog="$(OPENAI_API_KEY=test-key OTOMO_DIFFLOG="$STUB" "$NOTES" changes v0.2.0)"
check "with a key the changes are DiffLog's, headings below the notes' own" bash -c '
  [[ "$1" == $'"'"'### Release notes\n\n### ✨ Features\n\n- Second feature (abc1234)'"'"'* ]]' _ "$from_difflog"
check "fenced code is left alone" contains "$from_difflog" $'```sh\n# a comment\n```'
check "DiffLog gets the range since the previous release, Markdown and the prompt" bash -c '
  a="$(cat "$1")"
  [[ "$a" == *"generate --path "*" --from v0.1.0 --to HEAD --format Markdown --output "*" --system-prompt-file "*"/scripts/release-notes-prompt.txt"* ]]' \
  _ "$DIFFLOG_STUB_ARGS"
check "and the key, through the environment only" bash -c '
  [[ "$(cat "$1")" == *"key seen"* && "$(cat "$1")" != *test-key* ]]' _ "$DIFFLOG_STUB_ARGS"
failed_difflog="$(DIFFLOG_STUB_FAIL=1 OPENAI_API_KEY=k OTOMO_DIFFLOG="$STUB" "$NOTES" changes v0.2.0 2>"$WORK/difflog-warn")"
check "a failing DiffLog falls back to git-cliff" bash -c '[[ "$1" == "$2" ]]' _ "$failed_difflog" "$cliff_only"
check "with a warning" contains "$(cat "$WORK/difflog-warn")" "DiffLog wrote no release notes"
empty_difflog="$(DIFFLOG_STUB_OUT=$'\n  \n' OPENAI_API_KEY=k OTOMO_DIFFLOG="$STUB" "$NOTES" changes v0.2.0 2>/dev/null)"
check "and so does one that writes nothing" bash -c '[[ "$1" == "$2" ]]' _ "$empty_difflog" "$cliff_only"
OPENAI_API_KEY=k OTOMO_DIFFLOG="$STUB" "$NOTES" changes v0.2.0 --out "$WORK/changes/changes.md" >/dev/null
with_changes="$("$NOTES" notes v0.2.0 --changes "$WORK/changes/changes.md")"
check "notes --changes take the changes from the file" bash -c '
  [[ "$1" == *$'"'"'## Changes since v0.1.0\n\n<!-- otomo:changes -->\n### Release notes'"'"'* &&
     "$1" == *$'"'"'```\n<!-- /otomo:changes -->'"'"' && "$1" != *"Fix after the prerelease"* ]]' _ "$with_changes"
: > "$WORK/changes/empty.md"
check "an empty changes file is refused" fails "$NOTES" notes v0.2.0 --changes "$WORK/changes/empty.md"

# --- Pushing an image (scripts/push-image.sh) -------------------------------------------------------------------------
# A stand-in docker: fails the first $DOCKER_STUB_FAILS pushes like ghcr.io does, then prints a digest.
mkdir -p "$WORK/docker-bin"
cat > "$WORK/docker-bin/docker" <<'STUB'
#!/usr/bin/env bash
n=$(( $(cat "$DOCKER_STUB_COUNT" 2>/dev/null || echo 0) + 1 ))
echo "$n" > "$DOCKER_STUB_COUNT"
echo "4e1cc5b8222f: Pushed"
if (( n <= DOCKER_STUB_FAILS )); then echo "unknown blob" >&2; exit 1; fi
[[ "${DOCKER_STUB_NO_DIGEST:-}" == 1 ]] || echo "sha-1-amd64: digest: sha256:$(printf 'a%.0s' {1..64}) size: 1234"
STUB
chmod 755 "$WORK/docker-bin/docker"
push_image() {
  rm -f "$WORK/push-count" "$WORK/push-digest"
  env PATH="$WORK/docker-bin:$PATH" DOCKER_STUB_COUNT="$WORK/push-count" OTOMO_PUSH_RETRY_SECONDS=0 "$@" \
    "$ROOT/scripts/push-image.sh" ghcr.io/example/otomo-server:sha-1-amd64 "$WORK/push-digest"
}
check "a push writes its digest" push_image DOCKER_STUB_FAILS=0
check "and only the digest" bash -c '[[ "$(cat "$1")" =~ ^sha256:a{64}$ ]]' _ "$WORK/push-digest"
check "a push the registry refuses is tried again" push_image DOCKER_STUB_FAILS=2
check "until it works" bash -c '[[ "$(cat "$1")" == 3 && -s "$2" ]]' _ "$WORK/push-count" "$WORK/push-digest"
check "three refused pushes fail" fails push_image DOCKER_STUB_FAILS=3
check "without a digest" bash -c '[[ ! -e "$1" ]]' _ "$WORK/push-digest"
check "a push that names no digest fails" fails push_image DOCKER_STUB_FAILS=0 DOCKER_STUB_NO_DIGEST=1

echo "$PASSED passed, $FAILED failed"
(( FAILED == 0 ))
