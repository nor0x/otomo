#!/usr/bin/env bash
# Checks a macOS app package from scripts/package-macos.sh (spec 21 NA-06, NA-10, D61) on macOS, as the CI's macOS
# native job does:
#   - package-macos.sh stops when only some Apple secrets are set;
#   - the zip holds otomo.app, signed (ad-hoc or Developer ID) and valid under codesign --strict;
#   - Info.plist: the bundle ID io.otomo.app, the versions of D46, the otomo:// URL type, the icon;
#   - the SPA in Contents/Resources/wwwroot (no _dev pages) and the signed server in Contents/MonoBundle/server/<rid>/;
#   - started with a throwaway HOME, the app starts its bundled server, which answers /health/ready; SIGTERM quits the
#     app, which stops the server first.
# The app's window opens on the machine's display: run it on a CI runner or a machine you are not using.
#
# Usage: scripts/test-macos-app.sh <otomo-<version>-macos-<arch>[-adhoc].zip>
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
(( $# == 1 )) || { sed -n '2,13p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }
ZIP="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"
[[ "$(uname -s)" == Darwin ]] || { echo "test-macos-app.sh runs on macOS only" >&2; exit 2; }
[[ "$(basename "$ZIP")" =~ ^otomo-([0-9]+\.[0-9]+\.[0-9]+)(-[0-9A-Za-z.-]+)?-macos-(arm64|x64)(-adhoc)?\.zip$ ]] \
  || { echo "not a macOS package name: $ZIP" >&2; exit 2; }
SHORT="${BASH_REMATCH[1]}"
ARCH="${BASH_REMATCH[3]}"
ADHOC="${BASH_REMATCH[4]}"
RID="osx-$ARCH"

passed=0
ok() { passed=$((passed + 1)); echo "ok   $*"; }
fail() { echo "FAIL $*" >&2; exit 1; }

WORK="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/otomo-macos-test.XXXXXX")"
APP_PID=""
cleanup() {
  [[ -z "$APP_PID" ]] || kill -KILL "$APP_PID" 2>/dev/null || true
  # Only a server started from this test's copy of the app.
  pkill -KILL -f "$WORK/otomo.app/Contents/MonoBundle/server/" 2>/dev/null || true
  rm -rf "$WORK"
}
trap cleanup EXIT

# Partial secrets stop the packaging before it builds anything.
if APPLE_TEAM_ID=TEAMID0000 "$ROOT/scripts/package-macos.sh" --app "$WORK/none.app" --version 0.0.1 2> "$WORK/partial.err"; then
  fail "package-macos.sh ran with one Apple secret of six"
fi
grep -q 'Developer ID signing needs all of' "$WORK/partial.err" || fail "partial secrets: $(cat "$WORK/partial.err")"
ok "package-macos.sh stops when only some Apple secrets are set"

ditto -x -k "$ZIP" "$WORK"
[[ "$(cd "$WORK" && ls -A | grep -v '^partial.err$')" == otomo.app ]] || fail "the zip holds more than otomo.app: $(ls -A "$WORK")"
APP="$WORK/otomo.app"
ok "the zip holds otomo.app"

codesign --verify --deep --strict --verbose=2 "$APP" 2> "$WORK/codesign.txt" || fail "codesign: $(cat "$WORK/codesign.txt")"
signature="$(codesign -dv "$APP" 2>&1)"
if [[ -n "$ADHOC" ]]; then
  grep -q '^Signature=adhoc' <<<"$signature" || fail "an -adhoc package that is not ad-hoc signed: $signature"
else
  grep -q '^Authority=Developer ID Application' <<<"$signature" || fail "not signed with Developer ID: $signature"
  spctl --assess --type execute "$APP" || fail "Gatekeeper refuses the app"
fi
ok "signature valid (${ADHOC:+ad-hoc}${ADHOC:-Developer ID})"

plist() { /usr/libexec/PlistBuddy -c "Print :$1" "$APP/Contents/Info.plist"; }
[[ "$(plist CFBundleIdentifier)" == io.otomo.app ]] || fail "CFBundleIdentifier $(plist CFBundleIdentifier)"
[[ "$(plist CFBundleShortVersionString)" == "$SHORT" ]] || fail "CFBundleShortVersionString $(plist CFBundleShortVersionString), not $SHORT"
[[ "$(plist CFBundleVersion)" =~ ^[0-9]+$ ]] || fail "CFBundleVersion $(plist CFBundleVersion)"
[[ "$(plist CFBundleURLTypes:0:CFBundleURLSchemes:0)" == otomo ]] || fail "no otomo:// URL type"
icon="$(plist CFBundleIconFile 2>/dev/null || true)"
[[ -n "$icon" && -f "$APP/Contents/Resources/${icon%.icns}.icns" ]] || fail "no icon (CFBundleIconFile '$icon')"
ok "Info.plist: io.otomo.app $SHORT ($(plist CFBundleVersion)), otomo://, icon $icon"

[[ -f "$APP/Contents/Resources/wwwroot/index.html" ]] || fail "no Contents/Resources/wwwroot/index.html"
[[ ! -e "$APP/Contents/Resources/wwwroot/_dev" ]] || fail "the Release app has the _dev pages"
ok "the SPA is in Contents/Resources/wwwroot"

server="$APP/Contents/MonoBundle/server/$RID/otomo-server"
[[ -x "$server" ]] || fail "no executable $server"
codesign --verify --strict "$server" || fail "the server is not validly signed"
file -b "$server" | grep -q "Mach-O 64-bit executable ${ARCH/x64/x86_64}" || fail "the server is $(file -b "$server")"
ok "the server is in Contents/MonoBundle/server/$RID and signed"

# Start with a throwaway home (the app's data folder is ~/Library/Application Support/otomo) and no sandbox engine.
HOME_DIR="$WORK/home"
mkdir -p "$HOME_DIR"
main="$APP/Contents/MacOS/$(plist CFBundleExecutable)"
HOME="$HOME_DIR" Otomo__Sandbox__Provider=None "$main" > "$WORK/app.log" 2>&1 &
APP_PID=$!
server_pid=""
for _ in $(seq 1 120); do
  kill -0 "$APP_PID" 2>/dev/null || { cat "$WORK/app.log" >&2; fail "the app exited before it started a server"; }
  server_pid="$(pgrep -f "^$server " | head -n 1 || true)"
  [[ -n "$server_pid" ]] && break
  sleep 1
done
[[ -n "$server_pid" ]] || { cat "$WORK/app.log" >&2; fail "the app started no server from the bundle within 120 s"; }
port="$(ps -o args= -p "$server_pid" | sed -n 's|.*--urls http://127\.0\.0\.1:\([0-9]*\).*|\1|p')"
[[ -n "$port" ]] || fail "no --urls in the server's arguments"
ready=""
for _ in $(seq 1 90); do
  if curl -fsS -o /dev/null "http://127.0.0.1:$port/health/ready"; then ready=1; break; fi
  sleep 1
done
[[ -n "$ready" ]] || { cat "$WORK/app.log" >&2; fail "the bundled server did not answer /health/ready within 90 s"; }
[[ -d "$HOME_DIR/Library/Application Support/otomo" ]] || fail "no data folder in ~/Library/Application Support/otomo"
ok "the app started its bundled server (pid $server_pid, port $port), ready"

kill -TERM "$APP_PID"
for _ in $(seq 1 60); do
  kill -0 "$APP_PID" 2>/dev/null || break
  sleep 1
done
kill -0 "$APP_PID" 2>/dev/null && { cat "$WORK/app.log" >&2; fail "the app did not quit within 60 s of SIGTERM"; }
APP_PID=""
kill -0 "$server_pid" 2>/dev/null && fail "the server still runs after the app quit"
ok "SIGTERM quit the app and stopped the server"

echo "$passed checks passed"
