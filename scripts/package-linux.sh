#!/usr/bin/env bash
# Packages a published Linux desktop app as an AppImage that updates itself (spec 21 §6.7, NA-10, D45; spec 24, D68):
#   otomo-<version>-<arch>.AppImage                 the app, from the self-contained publish folder of
#                                                   scripts/publish-desktop.sh (NA-06, D40), files and modes kept
#   releases.<rid>.json, io.otomo.app-<version>-<rid>-full.nupkg
#                                                   the update feed of the release (Velopack channel <rid>)
#
# Usage: scripts/package-linux.sh <rid> [--publish-dir <folder>] [--out <folder>] [--release-notes <file>]
#        scripts/package-linux.sh --fetch-tools [<rid>]
#   <rid>            linux-x64 or linux-arm64
#   --publish-dir    the publish folder (default: artifacts/desktop/<rid>)
#   --out            where the AppImage and the feed go (default: artifacts/packages)
#   --release-notes  Markdown notes of this version (scripts/release.sh changes) for the package, which the app shows
#                    with the update (spec 24 §7, D84)
#   --fetch-tools    restore vpk, the pinned dotnet tool of .config/dotnet-tools.json; nothing else downloads anything
# The version in the file name is the one the publish was built with (its deps.json), so -p:Version=… of the publish
# decides it, and so does the version Velopack's updater compares.
#
# The AppImage holds the publish folder in usr/bin (Velopack's updater finds itself only there, beside its UpdateNix and
# sq.version), AppRun links to its launcher, the desktop entry io.otomo.app.desktop (src/Otomo.App.Linux/Packaging,
# D42) and the icon io.otomo.app (SVG, and a 256 px PNG made with rsvg-convert), at the top and under usr/share for
# AppImage integration tools. vpk makes the image with the AppImage runtime of its own version and the system's
# mksquashfs. It bundles no system library: GTK 4.12+, WebKitGTK 6.0, libsecret, ICU, OpenSSL and FUSE come from the
# system (spec 21 §6.7). Not signed (D46); the release workflow publishes SHA-256 sums (spec 22 §9.1).
# Needs: the .NET SDK (vpk), mksquashfs with gzip (squashfs-tools), rsvg-convert (librsvg2-bin), desktop-file-validate
# (desktop-file-utils).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
APP_ID=io.otomo.app

usage() { sed -n '2,18p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }

arch_of_rid() {
  case "$1" in
    linux-x64) echo x86_64 ;;
    linux-arm64) echo aarch64 ;;
    *) echo "unknown runtime ID: $1 (linux-x64, linux-arm64)" >&2; exit 2 ;;
  esac
}

# vpk, the version .config/dotnet-tools.json pins (D68); it runs from the repository, where the manifest is.
vpk() { (cd "$ROOT" && dotnet tool run vpk -- "$@"); }

(( $# >= 1 )) || usage
if [[ "$1" == --fetch-tools ]]; then
  shift
  (( $# <= 1 )) || usage
  [[ -z "${1:-}" ]] || arch_of_rid "$1" >/dev/null
  (cd "$ROOT" && dotnet tool restore)
  exit 0
fi

RID="$1"
shift
ARCH="$(arch_of_rid "$RID")"
PUBLISH="$ROOT/artifacts/desktop/$RID"
OUT="$ROOT/artifacts/packages"
NOTES=""
while (( $# > 0 )); do
  case "$1" in
    --publish-dir) shift; PUBLISH="${1:?--publish-dir needs a folder}" ;;
    --out) shift; OUT="${1:?--out needs a folder}" ;;
    --release-notes) shift; NOTES="${1:?--release-notes needs a file}" ;;
    *) echo "unknown option: $1" >&2; usage ;;
  esac
  shift
done

for tool in rsvg-convert desktop-file-validate mksquashfs dotnet; do
  command -v "$tool" >/dev/null || { echo "missing: $tool" >&2; exit 2; }
done
mksquashfs -help 2>&1 | grep -qw gzip || { echo "mksquashfs cannot write gzip (vpk needs it): install squashfs-tools" >&2; exit 2; }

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
# vpk takes a folder named *.AppDir as the image's content and only adds its updater files to usr/bin.
APPDIR="$STAGE/otomo.AppDir"
mkdir -p "$APPDIR/usr/share/applications" \
  "$APPDIR/usr/share/icons/hicolor/scalable/apps" "$APPDIR/usr/share/icons/hicolor/256x256/apps"

# The app, with its modes (a reflink copy where the file system can, so 400 MB cost nothing on btrfs or XFS).
cp -a --reflink=auto "$PUBLISH" "$APPDIR/usr/bin"
ln -s usr/bin/Otomo.App.Linux "$APPDIR/AppRun"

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

# vpk: the AppImage (with Velopack's UpdateNix and sq.version in usr/bin), the full package that carries it, and the
# feed of channel <rid> (D68). No deltas yet (spec 24 §11). --runtime: the architecture is the runtime ID's, not read
# from the launcher.
# --releaseNotes: the notes go into the package and the feed, where the app reads them with the update (D84).
rm -f "$TARGET"
notes=()
if [[ -n "$NOTES" ]]; then
  [[ -s "$NOTES" ]] || { echo "no release notes in $NOTES" >&2; exit 2; }
  notes=(--releaseNotes "$(cd "$(dirname "$NOTES")" && pwd)/$(basename "$NOTES")")
fi
echo "Packaging $PUBLISH as $TARGET"
vpk pack --packId "$APP_ID" --packVersion "$VERSION" --packTitle otomo --packAuthors otomo \
  --channel "$RID" --runtime "$RID" --packDir "$APPDIR" --mainExe Otomo.App.Linux --delta None \
  "${notes[@]}" \
  --outputDir "$STAGE/releases" --skip-updates --yes --legacyConsole >"$STAGE/vpk.log" 2>&1 \
  || { cat "$STAGE/vpk.log" >&2; echo "vpk pack failed" >&2; exit 1; }
made="$STAGE/releases/$APP_ID-$RID.AppImage"
[[ -x "$made" ]] || { cat "$STAGE/vpk.log" >&2; ls -la "$STAGE/releases" >&2; echo "vpk made no AppImage" >&2; exit 1; }
mv "$made" "$TARGET"
# The feed keeps Velopack's names: the feed names its packages, and the app asks for them by these names.
for f in "$STAGE/releases"/*; do
  case "$(basename "$f")" in
    "releases.$RID.json"|"$APP_ID-$VERSION-$RID-full.nupkg") mv -f "$f" "$OUT/" ;;
    RELEASES-*|"assets.$RID.json") ;; # the legacy Squirrel feed and vpk upload's list: nothing reads them
    *) echo "unexpected vpk output: $f" >&2; exit 1 ;;
  esac
done
[[ -f "$OUT/releases.$RID.json" && -f "$OUT/$APP_ID-$VERSION-$RID-full.nupkg" ]] \
  || { cat "$STAGE/vpk.log" >&2; echo "vpk made no feed" >&2; exit 1; }
du -h "$TARGET" "$OUT/$APP_ID-$VERSION-$RID-full.nupkg"
