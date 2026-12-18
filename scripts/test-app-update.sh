#!/usr/bin/env bash
# The headless update test of the Linux app (spec 24 AU-06, D68): version A, run from its AppImage, updates to version
# B from a local feed through Settings → This device → Check for updates and "Restart to update".
#
# Builds two Release publishes of the Linux head with different versions (B reuses A's server and SPA, so only the head
# is built twice), packages both with scripts/package-linux.sh, copies A's AppImage to a writable folder as "the
# installed app", and runs scripts/test-native-linux.sh --appimage on it with only its update scenario: A gets
# OTOMO_UPDATE_URL=<B's package folder> (a Velopack feed in a folder), and app-test.mjs drives the button, waits for A
# to end and B to start from the same file, and checks B's version, its embedded server and A's data (an agent A made).
# Velopack's updater on Linux keeps the download in /var/tmp/velopack/io.otomo.app; the test removes that folder
# afterwards unless it was there before.
#
# Usage: scripts/test-app-update.sh [--packages <folder>] [--keep]
#   --packages <folder>  reuse (or keep, when it does not exist yet) the built packages in <folder>/a and <folder>/b
#   --keep               keep the work folders (logs, screenshots) even when the test passes
# Needs what scripts/publish-desktop.sh, scripts/package-linux.sh and scripts/test-native-linux.sh --appimage need.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
RID=linux-x64
FROM=0.1.0-update.1
TO=0.1.0-update.2
PACKAGES=""
KEEP=()
while (( $# > 0 )); do
  case "$1" in
    --packages) shift; PACKAGES="${1:?--packages needs a folder}" ;;
    --packages=*) PACKAGES="${1#*=}" ;;
    --keep) KEEP=(--keep) ;;
    *) echo "unknown option: $1" >&2; exit 2 ;;
  esac
  shift
done

WORK="$(mktemp -d "${TMPDIR:-/tmp}/otomo-update-test.XXXXXX")"
cleanup() {
  local status=$?
  if [[ $status == 0 && ${#KEEP[@]} == 0 ]]; then rm -rf "$WORK"; else echo "update test folder: $WORK" >&2; fi
  exit "$status"
}
trap cleanup EXIT INT TERM
[[ -n "$PACKAGES" ]] || PACKAGES="$WORK/packages"
PACKAGES="$(mkdir -p "$PACKAGES" && cd "$PACKAGES" && pwd)"

image() { echo "$PACKAGES/$1/otomo-$2-x86_64.AppImage"; }

if [[ ! -f "$(image a "$FROM")" || ! -f "$(image b "$TO")" ]]; then
  PUBLISH="$ROOT/artifacts/desktop/$RID"
  "$ROOT/scripts/publish-desktop.sh" "$RID" -p:Version="$FROM"
  "$ROOT/scripts/package-linux.sh" "$RID" --out "$PACKAGES/a"
  # B: the same app with a newer version; the server and the SPA are A's (copied out first, the publish replaces the
  # folder).
  rm -rf "$WORK/server"
  cp -a "$PUBLISH/server/$RID" "$WORK/server"
  "$ROOT/scripts/publish-desktop.sh" "$RID" -p:Version="$TO" -p:OtomoServerPrebuiltDir="$WORK/server" \
    -p:OtomoSpaPrebuiltDir="$ROOT/web/build"
  "$ROOT/scripts/package-linux.sh" "$RID" --out "$PACKAGES/b"
fi
[[ -f "$PACKAGES/b/releases.$RID.json" ]] || { echo "missing: $PACKAGES/b/releases.$RID.json" >&2; exit 1; }

# The installed app: a copy of A in a folder the test owns, which the updater replaces with B.
mkdir -p "$WORK/installed"
cp "$(image a "$FROM")" "$WORK/installed/otomo.AppImage"
chmod +x "$WORK/installed/otomo.AppImage"

OTOMO_TEST_ONLY=update \
  OTOMO_TEST_UPDATE_FEED="$PACKAGES/b" OTOMO_TEST_UPDATE_FROM="$FROM" OTOMO_TEST_UPDATE_TO="$TO" \
  OTOMO_TEST_UPDATE_IMAGE="$(image b "$TO")" \
  "$ROOT/scripts/test-native-linux.sh" "${KEEP[@]}" --appimage "$WORK/installed/otomo.AppImage"
