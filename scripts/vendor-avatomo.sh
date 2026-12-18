#!/usr/bin/env bash
# Copies avatomo into web/src/lib/vendor/avatomo/ byte-identical (spec 23 §5.3, D64).
#
#   scripts/vendor-avatomo.sh <path-to-avatomo>
#
# The vendored avatomo.js is never edited by hand. After an update, run the web tests: the five-seed snapshot
# (web/src/lib/avatars/avatomo.spec.ts) fails when a face changed, and a changed face needs a new decision entry.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
SRC="${1:?usage: scripts/vendor-avatomo.sh <path-to-avatomo>}"
DEST="$ROOT/web/src/lib/vendor/avatomo"

[[ -f "$SRC/avatomo.js" ]] || { echo "No avatomo.js in $SRC" >&2; exit 1; }
VERSION="$(sed -n "s/^  const VERSION = '\([^']*\)';$/\1/p" "$SRC/avatomo.js")"
[[ -n "$VERSION" ]] || { echo "Could not read the version from $SRC/avatomo.js" >&2; exit 1; }

mkdir -p "$DEST"
cp "$SRC/avatomo.js" "$DEST/avatomo.js"
# The project's license file, when it has one (the header of avatomo.js names the license either way).
for f in LICENSE LICENSE.md LICENSE.txt; do
  [[ -f "$SRC/$f" ]] && cp "$SRC/$f" "$DEST/LICENSE"
done
cmp -s "$SRC/avatomo.js" "$DEST/avatomo.js"
echo "Vendored avatomo $VERSION into ${DEST#"$ROOT/"}. Update the version in its README.md and avatomo.d.ts if it changed."
