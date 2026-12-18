#!/usr/bin/env bash
# Checks the Windows app packages from scripts/package-windows.sh (spec 21 NA-06, NA-08, NA-10, D62) under Git Bash on
# Windows, as the CI's Windows native job does:
#   - package-windows.sh stops when only one of the two certificate secrets is set;
#   - the zip holds one folder in Velopack's portable layout (spec 24, D68): Update.exe, and current\ with
#     Otomo.App.exe, sq.version, the SPA in wwwroot\ (no _dev pages) and otomo-server.exe in server\<rid>\; the
#     installer otomo-<version>-windows-<arch>-setup.exe and the update feed (releases.<rid>.json and its full package)
#     lie beside it;
#   - started with a throwaway %LOCALAPPDATA% and no sandbox engine, the app registers otomo:// for the user (pointing
#     at itself), starts its bundled server, which answers /health/ready; a second start with a link hands over to it
#     and exits; closing the window quits the app, which stops the server first;
#   - the MSIX, when given: the identity, version, publisher, the otomo protocol, the app, SPA and server inside, signed
#     or not as its name says. It is not installed.
# The app's window opens on the machine's desktop, and the registration stays in HKCU\Software\Classes\otomo: run it
# on a CI runner or a machine you are not using.
#
# Usage: scripts/test-windows-app.sh <otomo-<version>-windows-<arch>.zip> [<otomo-<version>-windows-<arch>[-unsigned].msix>]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
(( $# >= 1 && $# <= 2 )) || { sed -n '2,16p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }
case "$(uname -s)" in
  MINGW*|MSYS*|CYGWIN*) ;;
  *) echo "test-windows-app.sh runs on Windows (Git Bash) only" >&2; exit 2 ;;
esac
ZIP="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"
[[ "$(basename "$ZIP")" =~ ^otomo-([0-9]+\.[0-9]+\.[0-9]+)(-[0-9A-Za-z-]+\.([0-9]+))?-windows-(x64|arm64)\.zip$ ]] \
  || { echo "not a Windows zip name: $ZIP" >&2; exit 2; }
SHORT="${BASH_REMATCH[1]}"
STAGE="${BASH_REMATCH[3]:-99}"
ARCH="${BASH_REMATCH[4]}"
RID="win-$ARCH"
NAME="$(basename "$ZIP" .zip)"
MSIX=""
[[ $# == 2 ]] && MSIX="$(cd "$(dirname "$2")" && pwd)/$(basename "$2")"
TAR="$(cygpath -u "${SYSTEMROOT:-C:\\Windows}")/System32/tar.exe"

passed=0
ok() { passed=$((passed + 1)); echo "ok   $*"; }
fail() { echo "FAIL $*" >&2; exit 1; }

WORK="$(mktemp -d "${RUNNER_TEMP:-${TMPDIR:-/tmp}}/otomo-windows-test.XXXXXX")"
WORK="$(cd "$WORK" && pwd)"
APP_PID=""
SERVER_PID=""

# Process and registry work goes through PowerShell, which sees Windows process IDs.
cat > "$WORK/helper.ps1" <<'PS'
param([string]$Action, [string]$A = '', [string]$B = '', [string]$C = '')
$ErrorActionPreference = 'Stop'
switch ($Action) {
  'start' { (Start-Process -FilePath $A -PassThru).Id }
  'start-wait' {
    $p = Start-Process -FilePath $A -ArgumentList $B -PassThru
    if ($p.WaitForExit([int]$C * 1000)) { $p.ExitCode } else { 'timeout' }
  }
  'server' {
    Get-CimInstance Win32_Process -Filter "Name = 'otomo-server.exe'" |
      Where-Object { $_.ParentProcessId -eq [int]$A } |
      ForEach-Object { "$($_.ProcessId)`t$($_.CommandLine)" }
  }
  'count-servers' {
    @(Get-CimInstance Win32_Process -Filter "Name = 'otomo-server.exe'" | Where-Object { $_.ExecutablePath -like "$A*" }).Count
  }
  'alive' { if (Get-Process -Id ([int]$A) -ErrorAction SilentlyContinue) { 1 } else { 0 } }
  'close' {
    $p = Get-Process -Id ([int]$A)
    if (-not $p.CloseMainWindow()) { 'nowindow' }
    elseif ($p.WaitForExit([int]$B * 1000)) { 'exited' } else { 'timeout' }
  }
  'kill' { Stop-Process -Id ([int]$A) -Force -ErrorAction SilentlyContinue }
  'kill-under' {
    Get-CimInstance Win32_Process | Where-Object { $_.ExecutablePath -like "$A*" } |
      ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
  }
  'reg' {
    # '@' stands for an empty name (the key itself, or its default value, as in reg.exe); a bare '-' would be read
    # by powershell -File as a parameter. A missing value prints <missing>.
    $key = if ($A -eq '@') { 'HKCU:\Software\Classes\otomo' } else { "HKCU:\Software\Classes\otomo\$A" }
    $value = (Get-Item -LiteralPath $key).GetValue($(if ($B -eq '@') { '' } else { $B }))
    if ($null -eq $value) { '<missing>' } else { $value }
  }
}
PS
ps1() { powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$(cygpath -w "$WORK/helper.ps1")" "$@" | tr -d '\r'; }

cleanup() {
  # Only processes started from this test's copy of the app.
  ps1 kill-under "$(cygpath -w "$WORK/app")" >/dev/null 2>&1 || true
  rm -rf "$WORK"
}
trap cleanup EXIT

# One certificate secret without the other stops the packaging before it builds anything.
out="$(WINDOWS_CERT_BASE64=not-a-certificate WINDOWS_CERT_PASSWORD='' "$ROOT/scripts/package-windows.sh" --no-msix 2>&1)" \
  && fail "package-windows.sh accepted only WINDOWS_CERT_BASE64"
grep -q 'needs both WINDOWS_CERT_BASE64 and WINDOWS_CERT_PASSWORD' <<<"$out" || fail "unexpected refusal: $out"
ok "one certificate secret alone stops the packaging"

# --- the zip ----------------------------------------------------------------------------------------------------------
mkdir -p "$WORK/app"
"$TAR" -x -f "$(cygpath -w "$ZIP")" -C "$(cygpath -w "$WORK/app")"
ROOTDIR="$WORK/app/$NAME"
[[ "$(ls "$WORK/app")" == "$NAME" ]] || fail "the zip does not hold exactly the folder $NAME: $(ls "$WORK/app")"
[[ -f "$ROOTDIR/Update.exe" ]] || fail "no Update.exe (Velopack's portable layout)"
APP="$ROOTDIR/current"
[[ -f "$APP/sq.version" ]] || fail "no current/sq.version (Velopack's portable layout)"
grep -q "<channel>$RID</channel>" "$APP/sq.version" || fail "current/sq.version does not name the channel $RID"
EXE="$APP/Otomo.App.exe"
[[ -f "$EXE" ]] || fail "no Otomo.App.exe"
[[ -f "$APP/wwwroot/index.html" ]] || fail "no wwwroot/index.html"
[[ ! -e "$APP/wwwroot/_dev" ]] || fail "the Release app has the dev pages (wwwroot/_dev)"
SERVER="$APP/server/$RID/otomo-server.exe"
[[ -f "$SERVER" ]] || fail "no server/$RID/otomo-server.exe"
[[ ! -e "$APP/server/$RID/wwwroot" ]] || fail "the bundled server has its own wwwroot (D53)"
ok "the zip holds $NAME with Update.exe and current/ with Otomo.App.exe, wwwroot and server/$RID"
PACKAGES="$(dirname "$ZIP")"
VERSION="${NAME#otomo-}"; VERSION="${VERSION%-windows-*}"
for f in "$NAME-setup.exe" "releases.$RID.json" "io.otomo.app-$VERSION-$RID-full.nupkg"; do
  [[ -s "$PACKAGES/$f" ]] || fail "no $f beside the zip"
done
grep -q "\"io.otomo.app-$VERSION-$RID-full.nupkg\"" "$PACKAGES/releases.$RID.json" || fail "releases.$RID.json does not name the full package"
ok "the installer and the update feed (releases.$RID.json, its full package) are beside the zip"

# Start with a throwaway %LOCALAPPDATA% (the data folder is %LOCALAPPDATA%\otomo) and no sandbox engine.
export LOCALAPPDATA="$(cygpath -w "$WORK/local")"
export Otomo__Sandbox__Provider=None
mkdir -p "$WORK/local"
APP_PID="$(ps1 start "$(cygpath -w "$EXE")")"
[[ "$APP_PID" =~ ^[0-9]+$ ]] || fail "could not start the app: $APP_PID"
line=""
for _ in $(seq 1 120); do
  [[ "$(ps1 alive "$APP_PID")" == 1 ]] || fail "the app exited before it started a server"
  line="$(ps1 server "$APP_PID" | head -n 1)"
  [[ -n "$line" ]] && break
  sleep 1
done
[[ -n "$line" ]] || fail "the app started no server within 120 s"
SERVER_PID="${line%%$'\t'*}"
[[ "$line" == *"$(cygpath -w "$SERVER")"* ]] || fail "the server is not the bundled one: $line"
port="$(sed -n 's|.*--urls http://127\.0\.0\.1:\([0-9]*\).*|\1|p' <<<"$line")"
[[ -n "$port" ]] || fail "no --urls in the server's arguments: $line"
ready=""
for _ in $(seq 1 90); do
  if curl -fsS -o /dev/null "http://127.0.0.1:$port/health/ready"; then ready=1; break; fi
  sleep 1
done
[[ -n "$ready" ]] || fail "the bundled server did not answer /health/ready within 90 s"
[[ -d "$WORK/local/otomo" ]] || fail "no data folder in %LOCALAPPDATA%\\otomo"
ok "the app started its bundled server (pid $SERVER_PID, port $port), ready"

expected="\"$(cygpath -w "$EXE")\" \"%1\""
command="$(ps1 reg 'shell\open\command' @ || true)"
[[ "$command" == "$expected" ]] || fail "HKCU otomo command is '$command', expected '$expected'"
[[ "$(ps1 reg @ 'URL Protocol')" == "" && "$(ps1 reg @ @)" == "URL:otomo" ]] || fail "HKCU otomo is not a URL protocol"
ok "the app registered otomo:// for the user, pointing at itself"

second="$(ps1 start-wait "$(cygpath -w "$EXE")" 'otomo://open?route=/inbox' 60 || true)"
[[ "$second" == 0 ]] || fail "a second start with a link did not hand over and exit (result: $second)"
[[ "$(ps1 alive "$APP_PID")" == 1 ]] || fail "the running app ended when a second one started"
[[ "$(ps1 count-servers "$(cygpath -w "$APP")")" == 1 ]] || fail "a second start started another server"
ok "a second start with an otomo:// link handed over to the running app and exited"

closed="$(ps1 close "$APP_PID" 90 || true)"
[[ "$closed" == exited ]] || fail "closing the window did not quit the app within 90 s ($closed)"
APP_PID=""
for _ in $(seq 1 10); do
  [[ "$(ps1 alive "$SERVER_PID")" == 0 ]] && break
  sleep 1
done
[[ "$(ps1 alive "$SERVER_PID")" == 0 ]] || fail "the server still runs after the app quit"
ok "closing the window quit the app and stopped the server"

# --- the MSIX ---------------------------------------------------------------------------------------------------------
if [[ -n "$MSIX" ]]; then
  [[ "$(basename "$MSIX")" == "$NAME.msix" || "$(basename "$MSIX")" == "$NAME-unsigned.msix" ]] \
    || fail "the MSIX is not named like the zip: $MSIX"
  entries="$("$TAR" -t -f "$(cygpath -w "$MSIX")" | tr -d '\r')"
  for entry in AppxManifest.xml Otomo.App.exe wwwroot/index.html "server/$RID/otomo-server.exe"; do
    grep -qxF "$entry" <<<"$entries" || fail "the MSIX has no $entry"
  done
  grep -q '^wwwroot/_dev/' <<<"$entries" && fail "the MSIX has the dev pages (wwwroot/_dev)"
  manifest="$("$TAR" -x -O -f "$(cygpath -w "$MSIX")" AppxManifest.xml | tr -d '\r')"
  identity="$(grep -o '<Identity [^>]*>' <<<"$manifest" | head -n 1)"
  grep -q 'Name="io.otomo.app"' <<<"$identity" || fail "the MSIX identity is not io.otomo.app: $identity"
  grep -q "Version=\"$SHORT.$STAGE\"" <<<"$identity" || fail "the MSIX version is not $SHORT.$STAGE: $identity"
  grep -q '<uap:Protocol Name="otomo"' <<<"$manifest" || fail "the MSIX does not declare the otomo protocol"
  if [[ "$(basename "$MSIX")" == *-unsigned.msix ]]; then
    grep -q 'Publisher="CN=otomo, OID.2.25.311729368913984317654407730594956997722=1"' <<<"$identity" \
      || fail "the unsigned MSIX lacks the unsigned publisher: $identity"
    grep -qxF AppxSignature.p7x <<<"$entries" && fail "the unsigned MSIX has a signature"
  else
    grep -qxF AppxSignature.p7x <<<"$entries" || fail "the MSIX is not signed"
  fi
  ok "the MSIX: io.otomo.app $SHORT.$STAGE, the otomo protocol, the app, SPA and server, $( [[ "$MSIX" == *-unsigned.msix ]] && echo unsigned || echo signed)"
fi

echo "$passed checks passed"
