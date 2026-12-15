#!/usr/bin/env bash
# Automated test of the Linux app head without a desktop (spec 21 NA-05 §9.1, docs/guides/native-testing.md §4).
#
# Runs the debug build of src/Otomo.App.Linux in a headless sway on a private D-Bus session without activatable
# services, with private XDG and runtime folders, so nothing reaches the user's desktop, portals, notifications or data.
# scripts/native-linux/app-test.mjs then drives the app from outside, through WebKit's remote inspector
# (WEBKIT_INSPECTOR_HTTP_SERVER) and the process table; the app has no test code.
#
# Usage: scripts/test-native-linux.sh [--no-build] [--keep] [--published <folder> | --publish]
#   --no-build            use the existing debug builds of Otomo.Server.Host and Otomo.App.Linux
#   --keep                keep the work folder (logs, screenshots) even when the test passes
#   --published <folder>  test a self-contained Release publish (scripts/publish-desktop.sh linux-x64, NA-06) instead
#                         of the debug build: it must start its bundled server/linux-x64/otomo-server, and the app runs
#                         with an empty DOTNET_ROOT and a PATH without dotnet; no contract page (release build), plus
#                         a run without server/ that must show the error screen
#   --publish             run scripts/publish-desktop.sh linux-x64 first, then test artifacts/desktop/linux-x64
# The pairing scenario (NA-07) runs a second otomo-server in server mode on 127.0.0.1 with its own data folder (the
# debug build, or the publish's bundled server with --published) and gnome-keyring-daemon as the Secret Service on the
# private bus, with its keyring in the private XDG_DATA_HOME and a random password it never writes down.
# Needs: the .NET SDK (not for --published), sway, dbus-run-session, grim, ss, node (>= 22, for its WebSocket),
# gnome-keyring-daemon, secret-tool, busctl, and GTK 4 + WebKitGTK 6.0 (with libsecret). The work folder is created
# under $TMPDIR (default /tmp).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD=1
KEEP=0
PUBLISHED=""
PUBLISH=0
NODE=node
declare -A TOOL_PATHS=()
while (( $# > 0 )); do
  case "$1" in
    --no-build) BUILD=0 ;;
    --keep) KEEP=1 ;;
    --published) shift; PUBLISHED="${1:?--published needs a folder}" ;;
    --published=*) PUBLISHED="${1#*=}" ;;
    --publish) PUBLISH=1 ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

tools=(sway swaymsg dbus-run-session grim ss node gnome-keyring-daemon secret-tool busctl)
[[ -n "$PUBLISHED" ]] || tools+=(dotnet)
for tool in "${tools[@]}"; do
  command -v "$tool" >/dev/null || { echo "missing: $tool" >&2; exit 2; }
done

if [[ $PUBLISH == 1 ]]; then
  "$ROOT/scripts/publish-desktop.sh" linux-x64
  PUBLISHED="$ROOT/artifacts/desktop/linux-x64"
fi

if [[ -n "$PUBLISHED" ]]; then
  PUBLISHED="$(cd "$PUBLISHED" && pwd)"
  APP="$PUBLISHED/Otomo.App.Linux"
  REMOTE_SERVER="$PUBLISHED/server/linux-x64/otomo-server"
  # .NET installations the published app and server must not touch: every dotnet on PATH, and the usual places.
  DOTNET_ROOTS=(/usr/share/dotnet /usr/lib/dotnet /usr/lib64/dotnet "$HOME/.dotnet")
  IFS=: read -r -a path_dirs <<<"$PATH"
  for dir in "${path_dirs[@]}"; do
    [[ -n "$dir" && -x "$dir/dotnet" ]] || continue
    root="$(dirname "$(readlink -f "$dir/dotnet")")"
    # Only real installations (a shim such as mise's resolves to its own binary's folder).
    if [[ -d "$root/shared/Microsoft.NETCore.App" && " ${DOTNET_ROOTS[*]} " != *" $root "* ]]; then DOTNET_ROOTS+=("$root"); fi
  done
  # Resolved now, before PATH is replaced by a folder with only these tools (see below).
  for tool in node swaymsg grim ss gnome-keyring-daemon secret-tool busctl; do TOOL_PATHS[$tool]="$(command -v "$tool")"; done
  NODE="${TOOL_PATHS[node]}"
else
  if [[ $BUILD == 1 ]]; then
    # The app finds the server through the path its debug build records (spec 21 §9.1): build both, Debug.
    dotnet build "$ROOT/src/Otomo.Server.Host/Otomo.Server.Host.csproj" -c Debug -v q -nologo
    dotnet build "$ROOT/src/Otomo.App.Linux/Otomo.App.Linux.csproj" -c Debug -v q -nologo
  fi
  APP="$ROOT/src/Otomo.App.Linux/bin/Debug/net11.0/Otomo.App.Linux"
  REMOTE_SERVER="$ROOT/src/Otomo.Server.Host/bin/Debug/net11.0/otomo-server"
  # The app and the server it starts are framework-dependent debug builds: their launchers need the SDK's runtime.
  export DOTNET_ROOT="${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}"
fi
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

unset_env=(-u DISPLAY)
published_env=()
if [[ -n "$PUBLISHED" ]]; then
  unset_env+=(-u DOTNET_ROOT_X64 -u DOTNET_HOST_PATH)
  # A machine without .NET, as far as this process tree can tell: an empty DOTNET_ROOT, and a PATH that holds only
  # the tools the test itself runs (no dotnet). app-test.mjs also checks /proc/<pid>/maps against DOTNET_ROOTS.
  mkdir -p "$WORK/bin" "$WORK/no-dotnet"
  for tool in "${!TOOL_PATHS[@]}"; do ln -s "${TOOL_PATHS[$tool]}" "$WORK/bin/$tool"; done
  published_env=(PATH="$WORK/bin" DOTNET_ROOT="$WORK/no-dotnet"
    OTOMO_TEST_PUBLISHED="$PUBLISHED" OTOMO_TEST_DOTNET_ROOTS="$(IFS=:; echo "${DOTNET_ROOTS[*]}")")
fi

env "${unset_env[@]}" \
  XDG_RUNTIME_DIR="$WORK/runtime" \
  XDG_DATA_HOME="$WORK/xdg/data" XDG_CONFIG_HOME="$WORK/xdg/config" \
  XDG_CACHE_HOME="$WORK/xdg/cache" XDG_STATE_HOME="$WORK/xdg/state" \
  GDK_BACKEND=wayland GSETTINGS_BACKEND=memory NO_AT_BRIDGE=1 GTK_A11Y=none \
  Otomo__Sandbox__Provider=None \
  OTOMO_TEST_APP="$APP" OTOMO_TEST_WORK="$WORK" OTOMO_TEST_REMOTE_SERVER="$REMOTE_SERVER" \
  "${published_env[@]}" \
  "$NODE" "$ROOT/scripts/native-linux/app-test.mjs"
