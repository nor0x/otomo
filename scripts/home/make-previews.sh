#!/usr/bin/env bash
# Makes the built-in pack's preview images (spec 26 §6.2, HD-14) from the surface screenshots of Playwright test 46:
#   npm --prefix web run test:e2e -- e2e/01- e2e/46-home && ./scripts/home/make-previews.sh
# Each preview is 1600×1000 WebP, the top of the design; Room and Kanban follow the app and use the light scheme;
# Doodle has only a light theme.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SHOTS="$(ls -d "$ROOT"/web/test-results/46-home-built-in-designs*/ | head -1)"
OUT="$ROOT/src/Otomo.Server/Home/BuiltIn/previews"
mkdir -p "$OUT"
for design in room:light mission-control:dark kanban:light terminal:dark synthwave:dark pixel-party:dark realm:dark doodle:light; do
  name="${design%%:*}"
  scheme="${design##*:}"
  magick "$SHOTS/$name-$scheme-surface.png" -resize '1600x1000^' -gravity north -extent 1600x1000 \
    -strip -define webp:method=6 -quality 78 "$OUT/$name.webp"
  echo "$OUT/$name.webp $(stat -c %s "$OUT/$name.webp") bytes"
done
