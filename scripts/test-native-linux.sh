#!/usr/bin/env bash
# Automated test of the Linux app head without a desktop (spec 21 NA-05 §9.1, docs/guides/native-testing.md §4).
#
# Runs the debug build of src/Otomo.App.Linux in a headless sway on a private D-Bus session without activatable
# services, with private XDG and runtime folders, so nothing reaches the user's desktop, portals, notifications or data.
# scripts/native-linux/app-test.mjs then drives the app from outside, through WebKit's remote inspector
# (WEBKIT_INSPECTOR_HTTP_SERVER) and the process table; the app has no test code.
#
# Usage: scripts/test-native-linux.sh [--no-build] [--keep] [--published <folder> | --publish | --appimage <file>]
#   --no-build            use the existing debug builds of Otomo.Server.Host and Otomo.App.Linux
#   --keep                keep the work folder (logs, screenshots) even when the test passes
#   --published <folder>  test a self-contained Release publish (scripts/publish-desktop.sh linux-x64, NA-06) instead
#                         of the debug build: it must start its bundled server/linux-x64/otomo-server, and the app runs
#                         with an empty DOTNET_ROOT and a PATH without dotnet; no contract page (release build), plus
#                         a run without server/ that must show the error screen
#   --publish             run scripts/publish-desktop.sh linux-x64 first, then test artifacts/desktop/linux-x64
#   --appimage <file>     test the AppImage of scripts/package-linux.sh (NA-10, D45) as --published tests a publish
#                         folder: each launch runs from the AppImage's own read-only mount (FUSE, under the test's
#                         TMPDIR); its desktop entry and icon are installed into the private XDG folders the way AppImage
#                         integration tools do it (Exec=<file> %u); one more mount for the whole run gives the contents
#                         for the static checks and the remote server of the pairing scenario. No missing-server scenario
#                         (an AppImage cannot lose its server; --published covers it). Every AppImage start has
#                         APPIMAGELAUNCHER_DISABLE=1, so an AppImageLauncher binfmt handler runs it as it is.
# The pairing scenario (NA-07) runs a second otomo-server in server mode on 127.0.0.1 with its own data folder (the
# debug build, or the publish's bundled server with --published) and gnome-keyring-daemon as the Secret Service on the
# private bus, with its keyring in the private XDG_DATA_HOME and a random password it never writes down.
# The integrations scenario (NA-08) uses two stand-ins, both for the test only and both inside the work folder:
# scripts/native-linux/notification-server.py owns org.freedesktop.Notifications on the private bus and records what it
# is sent; a recorder .desktop entry, made the default for http, https, mailto and folders by a private mimeapps.list,
# writes what the app asks to open into artifacts/opened.txt instead of opening it. The test refuses to run unless GIO
# resolves each of them to the recorder. The app's own desktop entry (src/Otomo.App.Linux/Packaging) is installed into
# the private XDG_DATA_HOME, so `gio open otomo://…` reaches the app. File dialogs are driven with wtype.
# The sharing scenario (NA-11) runs afterwards as a second phase, with its own data folder, in a private user and
# network namespace (unshare) with two dummy interfaces: a "LAN" address 10.77.0.1 and a "Tailscale" address
# 100.100.77.1 that exist only there. The app listens on 0.0.0.0 only inside it; this process plays the phone over
# those addresses. Skipped where unprivileged user namespaces are not allowed. OTOMO_TEST_ONLY=sharing runs only it.
# Needs: the .NET SDK (not for --published or --appimage), fusermount3 or fusermount (for --appimage), sway, dbus-run-session, grim, ss, node (>= 22, for its WebSocket),
# gnome-keyring-daemon, secret-tool, busctl, gio, wtype, python3 with PyGObject, and GTK 4 + WebKitGTK 6.0 (with
# libsecret); for the sharing phase unshare (util-linux) and ip (iproute2), and zbarimg to read the QR code back if
# installed. The work folder is created under $TMPDIR (default /tmp).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILD=1
KEEP=0
PUBLISHED=""
PUBLISH=0
APPIMAGE=""
FIXTURE_PID=""
NODE=node
declare -A TOOL_PATHS=()
while (( $# > 0 )); do
  case "$1" in
    --no-build) BUILD=0 ;;
    --keep) KEEP=1 ;;
    --published) shift; PUBLISHED="${1:?--published needs a folder}" ;;
    --published=*) PUBLISHED="${1#*=}" ;;
    --publish) PUBLISH=1 ;;
    --appimage) shift; APPIMAGE="${1:?--appimage needs a file}" ;;
    --appimage=*) APPIMAGE="${1#*=}" ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

if [[ -n "$APPIMAGE" && ( -n "$PUBLISHED" || $PUBLISH == 1 ) ]]; then
  echo "--appimage cannot be combined with --published or --publish" >&2; exit 2
fi
tools=(sway swaymsg dbus-run-session grim ss node gnome-keyring-daemon secret-tool busctl gio wtype python3)
[[ -n "$PUBLISHED" || -n "$APPIMAGE" ]] || tools+=(dotnet)
FUSERMOUNT=()
if [[ -n "$APPIMAGE" ]]; then
  for tool in fusermount3 fusermount; do command -v "$tool" >/dev/null && FUSERMOUNT+=("$tool"); done
  (( ${#FUSERMOUNT[@]} > 0 )) || { echo "missing: fusermount3 or fusermount (to mount the AppImage)" >&2; exit 2; }
fi
for tool in "${tools[@]}"; do
  command -v "$tool" >/dev/null || { echo "missing: $tool" >&2; exit 2; }
done
# The sharing phase (NA-11) needs unshare and ip; without them it is skipped (below).
UNSHARE="$(command -v unshare || true)"
IP="$(command -v ip || true)"
python3 -c 'import gi; gi.require_version("Gio", "2.0"); from gi.repository import Gio' 2>/dev/null \
  || { echo "missing: PyGObject (python3 -c 'import gi')" >&2; exit 2; }

if [[ $PUBLISH == 1 ]]; then
  "$ROOT/scripts/publish-desktop.sh" linux-x64
  PUBLISHED="$ROOT/artifacts/desktop/linux-x64"
fi

if [[ -n "$PUBLISHED" || -n "$APPIMAGE" ]]; then
  if [[ -n "$APPIMAGE" ]]; then
    [[ -f "$APPIMAGE" && -x "$APPIMAGE" ]] || { echo "not an executable file: $APPIMAGE" >&2; exit 2; }
    APPIMAGE="$(realpath "$APPIMAGE")"
    APP="$APPIMAGE"
    # PUBLISHED and REMOTE_SERVER come from the AppImage's mount, once the work folder exists (below).
  else
    PUBLISHED="$(cd "$PUBLISHED" && pwd)"
    APP="$PUBLISHED/Otomo.App.Linux"
    REMOTE_SERVER="$PUBLISHED/server/linux-x64/otomo-server"
  fi
  # .NET installations the published app and server must not touch: every dotnet on PATH, and the usual places.
  DOTNET_ROOTS=(/usr/share/dotnet /usr/lib/dotnet /usr/lib64/dotnet "$HOME/.dotnet")
  IFS=: read -r -a path_dirs <<<"$PATH"
  for dir in "${path_dirs[@]}"; do
    [[ -n "$dir" && -x "$dir/dotnet" ]] || continue
    root="$(dirname "$(readlink -f "$dir/dotnet")")"
    # Only real installations (a shim such as mise's resolves to its own binary's folder).
    if [[ -d "$root/shared/Microsoft.NETCore.App" && " ${DOTNET_ROOTS[*]} " != *" $root "* ]]; then DOTNET_ROOTS+=("$root"); fi
  done
  # Resolved now, before PATH is replaced by a folder with only these tools (see below). mv is for the app: Velopack's
  # updater swaps the AppImage with `mv -f` (spec 24 AU-06), as on every desktop.
  for tool in node swaymsg grim ss gnome-keyring-daemon secret-tool busctl gio wtype python3 mv "${FUSERMOUNT[@]}"; do
    TOOL_PATHS[$tool]="$(command -v "$tool")"
  done
  # The sharing phase's checks (NA-11); zbarimg is optional.
  for tool in ip zbarimg; do
    if command -v "$tool" >/dev/null; then TOOL_PATHS[$tool]="$(command -v "$tool")"; fi
  done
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

# --appimage: an empty environment for every AppImage start of this script (no display, no session bus), with
# APPIMAGELAUNCHER_DISABLE for machines where AppImageLauncher is the binfmt handler (it would ask in a dialog).
appimage_env=(env -i PATH=/usr/bin:/bin XDG_RUNTIME_DIR="$WORK/runtime" APPIMAGELAUNCHER_DISABLE=1 QT_QPA_PLATFORM=offscreen)
DESKTOP_SOURCE="$ROOT/src/Otomo.App.Linux/Packaging/io.otomo.app.desktop"
if [[ -n "$APPIMAGE" ]]; then
  # One read-only mount of the AppImage for the whole run, under its own folder (the app's launches mount it again,
  # each under $WORK/tmp): the contents for app-test.mjs's static checks and the pairing scenario's remote server.
  mkdir -p "$WORK/appimage/tmp" "$WORK/tmp"
  (exec "${appimage_env[@]}" TMPDIR="$WORK/appimage/tmp" "$APPIMAGE" --appimage-mount) >"$WORK/appimage/mount.out" 2>/dev/null &
  FIXTURE_PID=$!
  # Until cleanup() takes over (below): an early exit must not leave the mount behind.
  trap 'kill "$FIXTURE_PID" 2>/dev/null || true' EXIT
  for _ in $(seq 1 100); do [[ -s "$WORK/appimage/mount.out" ]] && break; sleep 0.1; done
  FIXTURE="$(head -n 1 "$WORK/appimage/mount.out" 2>/dev/null || true)"
  [[ -n "$FIXTURE" && -x "$FIXTURE/usr/bin/Otomo.App.Linux" ]] || { echo "the AppImage did not mount: $APPIMAGE" >&2; exit 1; }
  PUBLISHED="$FIXTURE/usr/bin"
  REMOTE_SERVER="$PUBLISHED/server/linux-x64/otomo-server"
  # Desktop integration as AppImage integration tools do it: the image's own entry with Exec pointing at the file,
  # and its icons in the (private) hicolor theme.
  DESKTOP_SOURCE="$FIXTURE/io.otomo.app.desktop"
  mkdir -p "$WORK/xdg/data/icons"
  cp -r "$FIXTURE/usr/share/icons/hicolor" "$WORK/xdg/data/icons/"
fi

# NA-08's recorder stand-in: the default handler for http, https, mailto and folders in this test's XDG folders only.
mkdir -p "$WORK/xdg/data/applications"
printf '#!/bin/sh\nfor arg in "$@"; do printf "%%s\\n" "$arg" >> "%s"; done\n' "$WORK/artifacts/opened.txt" > "$WORK/open-recorder.sh"
chmod +x "$WORK/open-recorder.sh"
cat > "$WORK/xdg/data/applications/otomo-test-recorder.desktop" <<RECORDER
[Desktop Entry]
Type=Application
Name=otomo test recorder
Exec=$WORK/open-recorder.sh %u
NoDisplay=true
MimeType=x-scheme-handler/http;x-scheme-handler/https;x-scheme-handler/mailto;inode/directory;
RECORDER
# The app's desktop entry (the AppImage's own with --appimage, NA-10), with Exec pointing at the app under test.
sed "s|^Exec=.*|Exec=$APP %u|" "$DESKTOP_SOURCE" > "$WORK/xdg/data/applications/io.otomo.app.desktop"
handlers=(x-scheme-handler/http x-scheme-handler/https x-scheme-handler/mailto inode/directory)
{
  echo "[Default Applications]"
  for type in "${handlers[@]}"; do echo "$type=otomo-test-recorder.desktop"; done
  echo "x-scheme-handler/otomo=io.otomo.app.desktop"
} > "$WORK/xdg/config/mimeapps.list"
# The guard: GIO, with the test's XDG folders, must pick the stand-ins; otherwise a real browser or file manager could
# open on this machine.
for type in "${handlers[@]}" x-scheme-handler/otomo; do
  expected=otomo-test-recorder.desktop
  [[ $type == x-scheme-handler/otomo ]] && expected=io.otomo.app.desktop
  default="$(env -u XDG_CURRENT_DESKTOP -u DBUS_SESSION_BUS_ADDRESS XDG_DATA_HOME="$WORK/xdg/data" \
    XDG_CONFIG_HOME="$WORK/xdg/config" gio mime "$type" 2>/dev/null | sed -n 1p)"
  [[ "$default" == *": $expected" ]] || { echo "refusing to run: GIO opens $type with '${default##*: }', not $expected" >&2; exit 1; }
done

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
  # The whole-run mount of --appimage: stopping its runtime unmounts it (fusermount -u if it did not).
  if [[ -n "$FIXTURE_PID" ]]; then
    kill "$FIXTURE_PID" 2>/dev/null || true
    wait "$FIXTURE_PID" 2>/dev/null || true
    if [[ -n "${FIXTURE:-}" ]]; then
      for _ in $(seq 1 20); do grep -qF " $FIXTURE " /proc/self/mounts || break; sleep 0.1; done
      if grep -qF " $FIXTURE " /proc/self/mounts; then "${FUSERMOUNT[0]}" -u "$FIXTURE" || true; fi
    fi
  fi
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

# --unsupported-gpu: sway before 1.10 (Ubuntu 24.04's 1.9) refuses to start when the proprietary Nvidia module is
# loaded, even with the headless backend and the pixman renderer, which never touch the GPU.
env -u WAYLAND_DISPLAY -u DISPLAY -u DBUS_SESSION_BUS_ADDRESS -u SWAYSOCK -u XDG_CURRENT_DESKTOP \
  XDG_RUNTIME_DIR="$WORK/runtime" \
  XDG_DATA_HOME="$WORK/xdg/data" XDG_CONFIG_HOME="$WORK/xdg/config" \
  XDG_CACHE_HOME="$WORK/xdg/cache" XDG_STATE_HOME="$WORK/xdg/state" \
  WLR_BACKENDS=headless WLR_LIBINPUT_NO_DEVICES=1 WLR_RENDERER=pixman \
  dbus-run-session --config-file="$WORK/bus.conf" -- sway --unsupported-gpu -c "$WORK/sway.conf" >"$WORK/artifacts/sway.log" 2>&1 &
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
  unset_env+=(-u DOTNET_ROOT_X64 -u DOTNET_HOST_PATH -u APPIMAGE -u APPDIR)
  # A machine without .NET, as far as this process tree can tell: an empty DOTNET_ROOT, and a PATH that holds only
  # the tools the test itself runs (no dotnet). app-test.mjs also checks /proc/<pid>/maps against DOTNET_ROOTS.
  mkdir -p "$WORK/bin" "$WORK/no-dotnet"
  for tool in "${!TOOL_PATHS[@]}"; do ln -s "${TOOL_PATHS[$tool]}" "$WORK/bin/$tool"; done
  published_env=(PATH="$WORK/bin" DOTNET_ROOT="$WORK/no-dotnet"
    OTOMO_TEST_PUBLISHED="$PUBLISHED" OTOMO_TEST_DOTNET_ROOTS="$(IFS=:; echo "${DOTNET_ROOTS[*]}")")
  # --appimage: each launch mounts under $WORK/tmp (the runtime's TMPDIR), and starts the AppImage as it is.
  [[ -z "$APPIMAGE" ]] || published_env+=(OTOMO_TEST_APPIMAGE="$APPIMAGE" TMPDIR="$WORK/tmp"
    APPIMAGELAUNCHER_DISABLE=1 QT_QPA_PLATFORM=offscreen)
fi

test_env=(env "${unset_env[@]}"
  XDG_RUNTIME_DIR="$WORK/runtime"
  XDG_DATA_HOME="$WORK/xdg/data" XDG_CONFIG_HOME="$WORK/xdg/config"
  XDG_CACHE_HOME="$WORK/xdg/cache" XDG_STATE_HOME="$WORK/xdg/state"
  GDK_BACKEND=wayland GSETTINGS_BACKEND=memory NO_AT_BRIDGE=1 GTK_A11Y=none
  Otomo__Sandbox__Provider=None
  OTOMO_TEST_APP="$APP" OTOMO_TEST_WORK="$WORK" OTOMO_TEST_REMOTE_SERVER="$REMOTE_SERVER"
  OTOMO_TEST_NOTIFICATION_SERVER="$ROOT/scripts/native-linux/notification-server.py"
  "${published_env[@]}")
status=0
if [[ "${OTOMO_TEST_ONLY:-}" != sharing ]]; then
  "${test_env[@]}" "$NODE" "$ROOT/scripts/native-linux/app-test.mjs" || status=$?
fi

# NA-11's sharing phase: the app may listen on 0.0.0.0 only inside a private network namespace of this test, never on
# this machine's interfaces. unshare makes a user and network namespace (root inside it only, to add the interfaces:
# lo, a "LAN" dummy lan0 with 10.77.0.1/24 and a default route via 10.77.0.254, a "Tailscale" dummy ts-test0 with
# 100.100.77.1), then a nested user namespace that maps the test back to its own uid (D-Bus checks it). The headless
# session's sockets are files, so sway, the bus and grim work from inside. Its own data folder; with --appimage the
# app runs from the run's mount of the AppImage (inside a user namespace fusermount's setuid bit does not apply).
if [[ -z "${OTOMO_TEST_ONLY:-}" || ",$OTOMO_TEST_ONLY," == *,sharing,* ]]; then
  if [[ -z "$UNSHARE" || -z "$IP" ]]; then
    echo "SKIP  the sharing scenario (NA-11): unshare and ip are needed for its private network namespace" >&2
  elif ! "$UNSHARE" --user --map-root-user --net /bin/true 2>/dev/null; then
    echo "SKIP  the sharing scenario (NA-11): this machine does not allow unprivileged user namespaces" >&2
  else
    mkdir -p "$WORK/sharing/data"
    sharing_app="$APP"
    [[ -z "$APPIMAGE" ]] || sharing_app="$PUBLISHED/Otomo.App.Linux"
    env UNSHARE="$UNSHARE" IP="$IP" TEST_UID="$(id -u)" TEST_GID="$(id -g)" \
      "$UNSHARE" --user --map-root-user --net -- /bin/sh -ec '
        "$IP" link set lo up
        "$IP" link add lan0 type dummy
        "$IP" addr add 10.77.0.1/24 dev lan0
        "$IP" link set lan0 up
        "$IP" route add default via 10.77.0.254 dev lan0
        "$IP" link add ts-test0 type dummy
        "$IP" addr add 100.100.77.1/32 dev ts-test0
        "$IP" link set ts-test0 up
        exec "$UNSHARE" --user --map-user="$TEST_UID" --map-group="$TEST_GID" -- "$@"' sharing-netns \
      "${test_env[@]}" XDG_DATA_HOME="$WORK/sharing/data" OTOMO_TEST_APP="$sharing_app" OTOMO_TEST_APPIMAGE= \
      OTOMO_TEST_PHASE=sharing OTOMO_TEST_UID="$(id -u)" \
      OTOMO_TEST_HOST_NETNS="$(readlink /proc/self/ns/net)" OTOMO_TEST_HOST_USERNS="$(readlink /proc/self/ns/user)" \
      "$NODE" "$ROOT/scripts/native-linux/app-test.mjs" || status=$?
  fi
fi
exit "$status"
