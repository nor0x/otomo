#!/usr/bin/env bash
# Automated test of the Linux app head without a desktop (spec 21 NA-05 §9.1, docs/guides/native-testing.md §4).
#
# Runs the debug build of src/Otomo.App.Linux in a headless sway on a private D-Bus session without activatable
# services, with private XDG and runtime folders, so nothing reaches the user's desktop, portals, notifications or data.
# scripts/native-linux/app-test.mjs then drives the app from outside, through WebKit's remote inspector
# (WEBKIT_INSPECTOR_HTTP_SERVER) and the process table; the app has no test code.
#
# Usage: scripts/test-native-linux.sh [--no-build] [--keep]
#   --no-build  use the existing debug builds of Otomo.Server.Host and Otomo.App.Linux
#   --keep      keep the work folder (logs, screenshots) even when the test passes
# Needs: the .NET SDK, sway, dbus-run-session, grim, node (>= 22, for its WebSocket), and GTK 4 + WebKitGTK 6.0.
# The work folder is created under $TMPDIR (default /tmp).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD=1
KEEP=0
for arg in "$@"; do
  case "$arg" in
    --no-build) BUILD=0 ;;
    --keep) KEEP=1 ;;
    *) echo "unknown option: $arg" >&2; exit 2 ;;
  esac
done

for tool in dotnet sway dbus-run-session grim node; do
  command -v "$tool" >/dev/null || { echo "missing: $tool" >&2; exit 2; }
done

if [[ $BUILD == 1 ]]; then
  # The app finds the server through the path its debug build records (spec 21 §9.1): build both, Debug.
  dotnet build "$ROOT/src/Otomo.Server.Host/Otomo.Server.Host.csproj" -c Debug -v q -nologo
  dotnet build "$ROOT/src/Otomo.App.Linux/Otomo.App.Linux.csproj" -c Debug -v q -nologo
fi
APP="$ROOT/src/Otomo.App.Linux/bin/Debug/net11.0/Otomo.App.Linux"
# The app and the server it starts are framework-dependent debug builds: their launchers need the SDK's runtime.
export DOTNET_ROOT="${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}"
[[ -x "$APP" ]] || { echo "not built: $APP" >&2; exit 2; }

WORK="$(mktemp -d "${TMPDIR:-/tmp}/otomo-native-test.XXXXXX")"
mkdir -p "$WORK/runtime" "$WORK/xdg/data" "$WORK/xdg/config" "$WORK/xdg/cache" "$WORK/xdg/state" "$WORK/artifacts"
chmod 700 "$WORK/runtime"

# A session bus without service folders: nothing (portals, notification daemons) is started on demand.
cat > "$WORK/bus.conf" <<'EOF'
<!DOCTYPE busconfig PUBLIC "-//freedesktop//DTD D-Bus Bus Configuration 1.0//EN"
 "http://www.freedesktop.org/standards/dbus/1.0/busconfig.dtd">
<busconfig>
  <type>session</type>
  <listen>unix:tmpdir=/tmp</listen>
  <auth>EXTERNAL</auth>
  <policy context="default">
    <allow send_destination="*" eavesdrop="true"/>
    <allow eavesdrop="true"/>
    <allow own="*"/>
  </policy>
</busconfig>
EOF
sed -i "s|unix:tmpdir=/tmp|unix:dir=$WORK/runtime|" "$WORK/bus.conf"

# The compositor writes its session's addresses for the test, then waits.
cat > "$WORK/sway.conf" <<EOF
output HEADLESS-1 resolution 1280x800
exec sh -c 'printf "export WAYLAND_DISPLAY=%s\nexport SWAYSOCK=%s\nexport DBUS_SESSION_BUS_ADDRESS=%s\n" "\$WAYLAND_DISPLAY" "\$SWAYSOCK" "\$DBUS_SESSION_BUS_ADDRESS" > "$WORK/session.env.tmp" && mv "$WORK/session.env.tmp" "$WORK/session.env"'
EOF

SESSION_PID=""
cleanup() {
  local status=$?
  if [[ -n "$SESSION_PID" ]] && kill -0 "$SESSION_PID" 2>/dev/null; then
    if [[ -f "$WORK/session.env" ]]; then
      (source "$WORK/session.env" && swaymsg exit >/dev/null 2>&1) || true
    fi
    sleep 1
    kill "$SESSION_PID" 2>/dev/null || true
    wait "$SESSION_PID" 2>/dev/null || true
  fi
  if [[ $status == 0 && $KEEP == 0 ]]; then
    rm -rf "$WORK"
  else
    echo "work folder (logs, screenshots): $WORK" >&2
  fi
  exit "$status"
}
trap cleanup EXIT INT TERM

env -u WAYLAND_DISPLAY -u DISPLAY -u DBUS_SESSION_BUS_ADDRESS -u SWAYSOCK -u XDG_CURRENT_DESKTOP \
  XDG_RUNTIME_DIR="$WORK/runtime" \
  XDG_DATA_HOME="$WORK/xdg/data" XDG_CONFIG_HOME="$WORK/xdg/config" \
  XDG_CACHE_HOME="$WORK/xdg/cache" XDG_STATE_HOME="$WORK/xdg/state" \
  WLR_BACKENDS=headless WLR_LIBINPUT_NO_DEVICES=1 WLR_RENDERER=pixman \
  dbus-run-session --config-file="$WORK/bus.conf" -- sway -c "$WORK/sway.conf" >"$WORK/artifacts/sway.log" 2>&1 &
SESSION_PID=$!

for _ in $(seq 1 100); do
  [[ -f "$WORK/session.env" ]] && break
  sleep 0.1
done
[[ -f "$WORK/session.env" ]] || { echo "the headless compositor did not start (see $WORK/artifacts/sway.log)" >&2; exit 1; }
# shellcheck disable=SC1091
source "$WORK/session.env"

env -u DISPLAY \
  XDG_RUNTIME_DIR="$WORK/runtime" \
  XDG_DATA_HOME="$WORK/xdg/data" XDG_CONFIG_HOME="$WORK/xdg/config" \
  XDG_CACHE_HOME="$WORK/xdg/cache" XDG_STATE_HOME="$WORK/xdg/state" \
  GDK_BACKEND=wayland GSETTINGS_BACKEND=memory NO_AT_BRIDGE=1 GTK_A11Y=none \
  Otomo__Sandbox__Provider=None \
  OTOMO_TEST_APP="$APP" OTOMO_TEST_WORK="$WORK" \
  node "$ROOT/scripts/native-linux/app-test.mjs"
