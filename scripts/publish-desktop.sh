#!/usr/bin/env bash
# Publishes a desktop app for one runtime ID into artifacts/desktop/<rid>/ (spec 21 NA-06, D40): the head, self-contained
# (runs without .NET installed), with the SPA in wwwroot/ and the self-contained otomo-server in server/<rid>/, which
# BundleServer.targets publishes from src/Otomo.Server.Host (or copies from -p:OtomoServerPrebuiltDir=<folder>).
# Packaging that folder (NA-10): scripts/package-linux.sh <rid> makes the AppImage (D45), scripts/package-macos.sh the
# macOS zip (D61); MSIX and zip are the Windows packaging task (spec 21 §9.1). For macOS the folder holds otomo.app, with
# the SPA in Contents/Resources/wwwroot/ and the server in Contents/MonoBundle/server/<rid>/.
#
# Usage: scripts/publish-desktop.sh <rid> [extra dotnet publish arguments]
#   <rid>  linux-x64, linux-arm64 (Linux GTK4 head), win-x64, win-arm64 (Otomo.App, on Windows),
#          osx-arm64, osx-x64 (Otomo.App.MacOS, on macOS)
#   e.g.   scripts/publish-desktop.sh linux-x64 -p:Version=0.2.0 -p:OtomoSpaPrebuiltDir=web/build
# Builds the SPA from source unless -p:OtomoSpaPrebuiltDir is passed (web/node_modules must exist: npm --prefix web ci).
# linux-x64 has been run on Linux and osx-arm64 in CI (spec 21 §9.1); the Windows rows are what NA-06 expects there.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

(( $# >= 1 )) || { sed -n '2,14p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }
RID="$1"
shift

case "$RID" in
  linux-x64|linux-arm64)
    head=(src/Otomo.App.Linux/Otomo.App.Linux.csproj) ;;
  win-x64|win-arm64)
    # Unpackaged with the Windows App SDK inside, so neither .NET nor the Windows App Runtime must be installed.
    head=(src/Otomo.App/Otomo.App.csproj -f net11.0-windows10.0.19041.0
          -p:OtomoAppTargetFrameworks=net11.0-windows10.0.19041.0 -p:WindowsPackageType=None
          -p:WindowsAppSDKSelfContained=true) ;;
  osx-arm64|osx-x64)
    # The publish folder gets otomo.app, with the server in Contents/MonoBundle/server/<rid>/ (D61); package-macos.sh
    # signs and zips it.
    head=(src/Otomo.App.MacOS/Otomo.App.MacOS.csproj) ;;
  *)
    echo "unknown runtime ID: $RID (linux-x64, linux-arm64, win-x64, win-arm64, osx-arm64, osx-x64)" >&2
    exit 2 ;;
esac

OUT="$ROOT/artifacts/desktop/$RID"
rm -rf "$OUT"
echo "Publishing the desktop app for $RID into $OUT"
dotnet publish "${head[@]}" -c Release -r "$RID" --self-contained -nologo -o "$OUT" "$@"

exe=otomo-server
[[ $RID == win-* ]] && exe=otomo-server.exe
if [[ $RID == osx-* ]]; then
  app="$OUT/otomo.app"
  [[ -x "$app/Contents/MonoBundle/server/$RID/$exe" ]] || { echo "missing: $app/Contents/MonoBundle/server/$RID/$exe" >&2; exit 1; }
  if [[ ! -f "$app/Contents/Resources/wwwroot/index.html" ]]; then
    echo "missing: $app/Contents/Resources/wwwroot/index.html; index.html files in the bundle:" >&2
    find "$app" -name index.html -not -path '*/server/*' >&2
    exit 1
  fi
  for d in "$app" "$app/Contents/MonoBundle/server/$RID" "$app/Contents/Resources/wwwroot"; do du -sh "$d"; done
  exit 0
fi
[[ -f "$OUT/server/$RID/$exe" ]] || { echo "missing: $OUT/server/$RID/$exe" >&2; exit 1; }
for d in "$OUT" "$OUT/server/$RID" "$OUT/wwwroot"; do du -sh "$d"; done
