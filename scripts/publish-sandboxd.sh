#!/usr/bin/env bash
# Publishes otomo-sandboxd (Native AOT) for linux-x64 and/or linux-arm64 into artifacts/sandboxd/<rid>/.
# The build runs in the SDK container of sandbox/images/base/Dockerfile (stage `sandboxd`), which cross-compiles with
# clang and the GNU cross toolchain, so both architectures build on any Docker host.
# Usage: ./scripts/publish-sandboxd.sh [x64] [arm64]   (default: both)
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

archs=("$@")
(( ${#archs[@]} > 0 )) || archs=(x64 arm64)
for arch in "${archs[@]}"; do
  case "$arch" in
    x64) platform=linux/amd64 ;;
    arm64) platform=linux/arm64 ;;
    *) echo "Unknown architecture: $arch (x64 or arm64)" >&2; exit 2 ;;
  esac
  dest="artifacts/sandboxd/linux-$arch"
  rm -rf "$dest"
  echo "Publishing otomo-sandboxd for linux-$arch"
  docker buildx build -f sandbox/images/base/Dockerfile --target sandboxd --platform "$platform" \
    --output "type=local,dest=$dest" .
  file "$dest/otomo-sandboxd" 2>/dev/null || ls -l "$dest/otomo-sandboxd"
done
