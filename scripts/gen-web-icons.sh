#!/usr/bin/env bash
# Draws the web app's icons (spec 19 UI-14) from the app icon of D45, so replacing those files changes the icon in
# the browser too: run this script after changing them and commit the results.
#   src/Otomo.App.Linux/Packaging/io.otomo.app.svg            → the manifest's "any" icons (192, 512)
#   src/Otomo.App.Shared/Resources/AppIcon/appicon*.svg        → the maskable icon (512) and the apple-touch icon (180)
#   site/favicon.svg, site/favicon-32.png                      → the favicon, the website's (scripts/site-favicon.mjs)
# Needs rsvg-convert (librsvg2-bin), which scripts/package-linux.sh uses as well.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

command -v rsvg-convert >/dev/null || { echo "rsvg-convert is missing (package librsvg2-bin)" >&2; exit 1; }

mark=src/Otomo.App.Linux/Packaging/io.otomo.app.svg
background=src/Otomo.App.Shared/Resources/AppIcon/appicon.svg
foreground=src/Otomo.App.Shared/Resources/AppIcon/appicon_foreground.svg
out=web/static/icons
mkdir -p "$out"

# The inner elements of an SVG file (everything between its <svg …> and </svg>), without comments.
inner() {
	awk '/<\/svg>/ { open = 0 } /<!--/ { comment = 1 } open && !comment { print } /-->/ { comment = 0 } /<svg[ >]/ { open = 1 }' "$1"
}

# The maskable icon is the full-bleed square with the ring inside the safe zone: both MauiIcon layers, one on the other.
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
{
	echo '<svg xmlns="http://www.w3.org/2000/svg" width="456" height="456" viewBox="0 0 456 456">'
	inner "$background"
	inner "$foreground"
	echo '</svg>'
} >"$work/maskable.svg"

rsvg-convert -w 192 -h 192 "$mark" -o "$out/icon-192.png"
rsvg-convert -w 512 -h 512 "$mark" -o "$out/icon-512.png"
rsvg-convert -w 512 -h 512 "$work/maskable.svg" -o "$out/icon-maskable-512.png"
rsvg-convert -w 180 -h 180 "$work/maskable.svg" -o "$out/apple-touch-icon.png"
# The tab shows the same face as the website's tab.
cp site/favicon.svg web/src/lib/assets/favicon.svg
cp site/favicon-32.png "$out/favicon-32.png"
echo "Wrote $out/*.png and web/src/lib/assets/favicon.svg"
