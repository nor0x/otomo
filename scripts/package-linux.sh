#!/usr/bin/env bash
# Packages a published Linux desktop app as an AppImage (spec 21 §6.7, NA-10, D45):
# artifacts/packages/otomo-<version>-<arch>.AppImage from the self-contained publish folder of
# scripts/publish-desktop.sh (NA-06, D40), whose files and modes it keeps as they are.
#
# Usage: scripts/package-linux.sh <rid> [--publish-dir <folder>] [--out <folder>]
#        scripts/package-linux.sh --fetch-tools [<rid>]
#   <rid>            linux-x64 or linux-arm64
#   --publish-dir    the publish folder (default: artifacts/desktop/<rid>)
#   --out            where the AppImage goes (default: artifacts/packages)
#   --fetch-tools    download the pinned appimagetool (for this machine) and AppImage runtime (for <rid>, default
#                    linux-x64) into the tools folder and check their SHA-256; nothing else ever downloads anything
# The version in the file name is the one the publish was built with (its deps.json), so -p:Version=… of the publish
# decides it. The tools folder is artifacts/tools, or $OTOMO_TOOLS_DIR. Every run checks the tools' SHA-256 again.
#
# The AppImage holds the publish folder in usr/lib/otomo (AppRun links to its launcher), the desktop entry
# io.otomo.app.desktop (src/Otomo.App.Linux/Packaging, D42) and the icon io.otomo.app (SVG, and a 256 px PNG made with
# rsvg-convert), at the top and under usr/share for AppImage integration tools. It bundles no system library: GTK 4.12+,
# WebKitGTK 6.0, libsecret, ICU, OpenSSL and FUSE come from the system (spec 21 §6.7). Not signed (D46); the release
# workflow publishes SHA-256 sums (spec 22 §9.1).
# Needs: rsvg-convert (librsvg2-bin), desktop-file-validate (desktop-file-utils), sha256sum, curl (for --fetch-tools).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TOOLS="${OTOMO_TOOLS_DIR:-$ROOT/artifacts/tools}"
APP_ID=io.otomo.app

# Pinned tools (D45). appimagetool runs on the build machine; the runtime is the AppImage's start code for the target.
APPIMAGETOOL_VERSION=1.9.1
declare -A APPIMAGETOOL_SHA256=(
  [x86_64]=ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0
  [aarch64]=f0837e7448a0c1e4e650a93bb3e85802546e60654ef287576f46c71c126a9158
)
RUNTIME_VERSION=20251108
declare -A RUNTIME_SHA256=(
  [x86_64]=2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d
  [aarch64]=00cbdfcf917cc6c0ff6d3347d59e0ca1f7f45a6df1a428a0d6d8a78664d87444
)

usage() { sed -n '2,15p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }

arch_of_rid() {
  case "$1" in
    linux-x64) echo x86_64 ;;
    linux-arm64) echo aarch64 ;;
    *) echo "unknown runtime ID: $1 (linux-x64, linux-arm64)" >&2; exit 2 ;;
  esac
}

host_arch() {
  case "$(uname -m)" in
    x86_64) echo x86_64 ;;
    aarch64|arm64) echo aarch64 ;;
    *) echo "no appimagetool for this machine ($(uname -m))" >&2; exit 2 ;;
  esac
}

appimagetool_path() { echo "$TOOLS/appimagetool-$APPIMAGETOOL_VERSION-$1.AppImage"; }
runtime_path() { echo "$TOOLS/runtime-$RUNTIME_VERSION-$1"; }

# Checks a file against its pinned SHA-256; with a third argument, first downloads it from that URL.
pinned() {
  local file="$1" sha="$2" url="${3:-}"
  if [[ -n "$url" && ! -f "$file" ]]; then
    mkdir -p "$(dirname "$file")"
    echo "Downloading $url"
    curl -fsSL --retry 3 -o "$file.part" "$url"
    mv "$file.part" "$file"
  fi
  [[ -f "$file" ]] || { echo "missing: $file (run: scripts/package-linux.sh --fetch-tools)" >&2; exit 1; }
  echo "$sha  $file" | sha256sum -c --quiet - >/dev/null 2>&1 \
    || { echo "SHA-256 mismatch: $file (expected $sha); delete it and fetch again" >&2; exit 1; }
}

fetch_tools() {
  local arch host
  arch="$(arch_of_rid "${1:-linux-x64}")"
  host="$(host_arch)"
  pinned "$(appimagetool_path "$host")" "${APPIMAGETOOL_SHA256[$host]}" \
    "https://github.com/AppImage/appimagetool/releases/download/$APPIMAGETOOL_VERSION/appimagetool-$host.AppImage"
  pinned "$(runtime_path "$arch")" "${RUNTIME_SHA256[$arch]}" \
    "https://github.com/AppImage/type2-runtime/releases/download/$RUNTIME_VERSION/runtime-$arch"
  chmod +x "$(appimagetool_path "$host")"
  echo "Tools ready in $TOOLS"
}

(( $# >= 1 )) || usage
if [[ "$1" == --fetch-tools ]]; then
  shift
  (( $# <= 1 )) || usage
  fetch_tools "${1:-}"
  exit 0
fi

RID="$1"
shift
ARCH="$(arch_of_rid "$RID")"
PUBLISH="$ROOT/artifacts/desktop/$RID"
OUT="$ROOT/artifacts/packages"
while (( $# > 0 )); do
  case "$1" in
    --publish-dir) shift; PUBLISH="${1:?--publish-dir needs a folder}" ;;
    --out) shift; OUT="${1:?--out needs a folder}" ;;
    *) echo "unknown option: $1" >&2; usage ;;
  esac
  shift
done

for tool in rsvg-convert desktop-file-validate sha256sum; do
  command -v "$tool" >/dev/null || { echo "missing: $tool" >&2; exit 2; }
done
HOST="$(host_arch)"
APPIMAGETOOL="$(appimagetool_path "$HOST")"
RUNTIME="$(runtime_path "$ARCH")"
pinned "$APPIMAGETOOL" "${APPIMAGETOOL_SHA256[$HOST]}"
pinned "$RUNTIME" "${RUNTIME_SHA256[$ARCH]}"

# The publish folder must be a Release publish of the Linux head for this runtime ID, with its bundled server.
[[ -d "$PUBLISH" ]] || { echo "no publish folder: $PUBLISH (run: scripts/publish-desktop.sh $RID)" >&2; exit 1; }
PUBLISH="$(cd "$PUBLISH" && pwd)"
[[ -x "$PUBLISH/Otomo.App.Linux" ]] || { echo "not a Linux app publish (no executable Otomo.App.Linux): $PUBLISH" >&2; exit 1; }
[[ -x "$PUBLISH/server/$RID/otomo-server" ]] || { echo "no bundled server: $PUBLISH/server/$RID/otomo-server" >&2; exit 1; }
[[ -f "$PUBLISH/wwwroot/index.html" ]] || { echo "no SPA: $PUBLISH/wwwroot/index.html" >&2; exit 1; }
[[ ! -e "$PUBLISH/wwwroot/_dev" ]] || { echo "a debug build (wwwroot/_dev exists): publish in Release" >&2; exit 1; }
VERSION="$(grep -o '"Otomo.App.Linux/[^"]*"' "$PUBLISH/Otomo.App.Linux.deps.json" | head -n 1 | sed 's|^"Otomo.App.Linux/||; s|"$||')"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]] \
  || { echo "cannot read the version from $PUBLISH/Otomo.App.Linux.deps.json" >&2; exit 1; }

mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
TARGET="$OUT/otomo-$VERSION-$ARCH.AppImage"
STAGE="$(mktemp -d "$OUT/.appdir.XXXXXX")"
trap 'rm -rf "$STAGE"' EXIT
APPDIR="$STAGE/otomo.AppDir"
mkdir -p "$APPDIR/usr/lib" "$APPDIR/usr/share/applications" \
  "$APPDIR/usr/share/icons/hicolor/scalable/apps" "$APPDIR/usr/share/icons/hicolor/256x256/apps"

# The app, with its modes (a reflink copy where the file system can, so 400 MB cost nothing on btrfs or XFS).
cp -a --reflink=auto "$PUBLISH" "$APPDIR/usr/lib/otomo"
ln -s usr/lib/otomo/Otomo.App.Linux "$APPDIR/AppRun"

# The desktop entry as the source has it (Exec=otomo: AppImage integration tools point it at the AppImage), plus the
# AppImage's version.
desktop="$APPDIR/usr/share/applications/$APP_ID.desktop"
cp "$ROOT/src/Otomo.App.Linux/Packaging/$APP_ID.desktop" "$desktop"
printf 'X-AppImage-Version=%s\n' "$VERSION" >> "$desktop"
desktop-file-validate "$desktop"
cp "$desktop" "$APPDIR/$APP_ID.desktop"

icon="$ROOT/src/Otomo.App.Linux/Packaging/$APP_ID.svg"
cp "$icon" "$APPDIR/usr/share/icons/hicolor/scalable/apps/$APP_ID.svg"
rsvg-convert -w 256 -h 256 "$icon" -o "$APPDIR/usr/share/icons/hicolor/256x256/apps/$APP_ID.png"
cp "$icon" "$APPDIR/$APP_ID.svg"
cp "$APPDIR/usr/share/icons/hicolor/256x256/apps/$APP_ID.png" "$APPDIR/.DirIcon"

# Reproducible timestamps inside the image: the commit's time unless the caller set one.
if [[ -z "${SOURCE_DATE_EPOCH:-}" ]] && git -C "$ROOT" rev-parse --git-dir >/dev/null 2>&1; then
  SOURCE_DATE_EPOCH="$(git -C "$ROOT" log -1 --format=%ct)"
  export SOURCE_DATE_EPOCH
fi

# appimagetool runs extracted into the stage folder (no FUSE mount while building, nothing left behind), takes the
# pinned runtime instead of downloading one, and leaves out AppStream metadata and update information (D45).
rm -f "$TARGET"
echo "Packaging $PUBLISH as $TARGET"
# APPIMAGELAUNCHER_DISABLE: where AppImageLauncher is the binfmt handler for AppImages, run appimagetool as it is.
(cd "$STAGE" && APPIMAGELAUNCHER_DISABLE=1 "$APPIMAGETOOL" --appimage-extract >/dev/null 2>&1)
ARCH="$ARCH" "$STAGE/squashfs-root/AppRun" --no-appstream --runtime-file "$RUNTIME" \
  "$APPDIR" "$TARGET" >"$STAGE/appimagetool.log" 2>&1 \
  || { cat "$STAGE/appimagetool.log" >&2; echo "appimagetool failed" >&2; exit 1; }
[[ -x "$TARGET" ]] || { cat "$STAGE/appimagetool.log" >&2; echo "appimagetool made no AppImage" >&2; exit 1; }
du -h "$TARGET"
