#!/usr/bin/env bash
# Pushes an image tag and writes the digest the registry gave it, for server-image.yml and images.yml (spec 22 §9.1).
# ghcr.io sometimes refuses a push that works a moment later ("unknown blob"), so a refused push is tried three times;
# layers that arrived are not sent again.
#
# Usage: scripts/push-image.sh <image:tag> <digest-file>
#   $OTOMO_PUSH_RETRY_SECONDS  the wait before the second try, doubled for the third (default 10)
set -euo pipefail

(( $# == 2 )) || { sed -n '2,7p' "$0" | sed 's/^# \{0,1\}//' >&2; exit 2; }
tag="$1"
file="$2"
wait="${OTOMO_PUSH_RETRY_SECONDS:-10}"
log="$(mktemp)"
trap 'rm -f "$log"' EXIT

for try in 1 2 3; do
  # pipefail: tee must not hide a failed push.
  if docker push "$tag" | tee "$log"; then break; fi
  if (( try == 3 )); then echo "::error::the push of $tag failed three times"; exit 1; fi
  echo "::warning::the push of $tag failed (try $try of 3); trying again in $wait s"
  sleep "$wait"
  wait=$((wait * 2))
done

digest="$(grep -oE 'digest: sha256:[0-9a-f]{64}' "$log" | tail -n 1 | cut -d' ' -f2 || true)"
[[ "$digest" =~ ^sha256:[0-9a-f]{64}$ ]] || { echo "::error::no digest in the push of $tag"; exit 1; }
echo "$digest" > "$file"
