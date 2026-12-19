#!/usr/bin/env bash
# Assembles the landing page (site/) and the assets it shares with the repository into one folder, for GitHub Pages
# (.github/workflows/pages.yml) or a local preview:
#
#   ./scripts/site.sh [out-dir]                       default out-dir: _site
#   python3 -m http.server 5179 --directory _site     preview
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
out="${1:-$root/_site}"

rm -rf "$out"
mkdir -p "$out/assets"
cp -R "$root/site/." "$out/"
cp "$root/avatomo/avatomo.js" \
	"$root/avatomo/brand/logo-svg.mjs" \
	"$root/avatomo/brand/otomo-logo-ink.svg" \
	"$root/avatomo/brand/otomo-logo-reversed.svg" \
	"$root/docs/images/room.png" \
	"$root/web/static/icons/apple-touch-icon.png" \
	"$out/assets/"
# The header logo without SVG masks, filled with the page's background (--bg in site/index.html): WebKit renders the
# masked o's of the logo files blurry at this size.
node --input-type=module -e "
import { createRequire } from 'node:module';
import { writeFileSync } from 'node:fs';
import { logoSVG } from '$root/avatomo/brand/logo-svg.mjs';
const Avatomo = createRequire('$root/')('./avatomo/avatomo.js');
writeFileSync('$out/assets/otomo-logo-site.svg', logoSVG(Avatomo, { paper: '#f7f5fc' }).svg + '\\n');
"
touch "$out/.nojekyll"
echo "wrote $out"
