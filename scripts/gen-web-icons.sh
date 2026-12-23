#!/usr/bin/env bash
# Draws the web app's icons (spec 19 UI-14) from the website's favicon (site/favicon.svg, made by
# scripts/site-favicon.mjs), so the browser tab, the installed app and the home screen show the same face (D86).
# Run this script after the site's favicon changes and commit the results.
#   site/favicon.svg     → the favicon and the manifest's "any" icons (192, 512): the rounded tile
#                        → the apple-touch icon (180): the tile as a full square, iOS rounds the corners itself
#                        → the maskable icon (512): the full square with the face inside the safe zone
#   site/favicon-32.png  → the PNG favicon for browsers without SVG favicons
# Needs rsvg-convert (librsvg2-bin), which scripts/package-linux.sh uses as well.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

command -v rsvg-convert >/dev/null || { echo "rsvg-convert is missing (package librsvg2-bin)" >&2; exit 1; }

favicon=site/favicon.svg
out=web/static/icons
mkdir -p "$out"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

# The tile without its rounded corners.
sed -E '0,/<rect /s/(<rect [^>]*)rx="[^"]*"/\1rx="0"/' "$favicon" >"$work/square.svg"
grep -q 'rx="0"' "$work/square.svg" || { echo "no rounded <rect> found in $favicon" >&2; exit 1; }

# The maskable icon: the same square, with the face shrunk to 80 % around the centre so that it stays inside the
# safe zone (the circle of 40 % radius) whatever mask the launcher applies. The tile's colour fills the bleed.
fill="$(grep -oE '<rect [^>]*fill="[^"]*"' "$favicon" | head -1 | sed -E 's/.*fill="([^"]*)"/\1/')"
{
	echo "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"64\" height=\"64\" viewBox=\"0 0 64 64\"><rect width=\"64\" height=\"64\" fill=\"$fill\"/>"
	echo '<g transform="translate(6.4 6.4) scale(0.8)">'
	# The square's content: everything inside its outer <svg …>…</svg>.
	perl -0pe 's/\A\s*<svg[^>]*>//; s/<\/svg>\s*\z//' "$work/square.svg"
	echo '</g></svg>'
} >"$work/maskable.svg"

rsvg-convert -w 192 -h 192 "$favicon" -o "$out/icon-192.png"
rsvg-convert -w 512 -h 512 "$favicon" -o "$out/icon-512.png"
rsvg-convert -w 512 -h 512 "$work/maskable.svg" -o "$out/icon-maskable-512.png"
rsvg-convert -w 180 -h 180 -b "$fill" "$work/square.svg" -o "$out/apple-touch-icon.png"
cp "$favicon" web/src/lib/assets/favicon.svg
cp site/favicon-32.png "$out/favicon-32.png"
echo "Wrote $out/*.png and web/src/lib/assets/favicon.svg"
