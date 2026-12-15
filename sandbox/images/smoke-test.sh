#!/usr/bin/env bash
# Smoke test of a sandbox image (spec 22 DP-04): sandboxd starts as `agent`, answers /v1/health with a throwaway token
# and the expected capabilities (and version), and rejects requests without the token.
#   sandbox/images/smoke-test.sh <image> <capabilities> [version]
#   sandbox/images/smoke-test.sh otomo-sandbox-full:dev shell,office-gen,office-convert,browser,desktop 0.1.0
set -euo pipefail
IMAGE="$1"
CAPABILITIES="$2"
VERSION="${3:-}"

dir="$(mktemp -d)"
token="$(od -An -N16 -tx1 /dev/urandom | tr -d ' \n')"
printf '%s' "$token" > "$dir/token"
chmod 0644 "$dir/token" # the container's agent (uid 1000) must read it; the token is a throwaway
id="$(docker run -d --rm -p 127.0.0.1::7000 -v "$dir/token:/run/otomo/token:ro" "$IMAGE")"
cleanup() {
  docker rm -f "$id" >/dev/null 2>&1 || true
  rm -rf "$dir"
}
trap cleanup EXIT

port="$(docker port "$id" 7000/tcp | head -n1 | sed 's/.*://')"
url="http://127.0.0.1:$port/v1/health"
health=""
for _ in $(seq 1 60); do
  if health="$(curl -fsS -H "Authorization: Bearer $token" "$url" 2>/dev/null)"; then break; fi
  sleep 1
done
if [ -z "$health" ]; then
  echo "::error::$IMAGE: sandboxd did not answer /v1/health"
  docker logs "$id" || true
  exit 1
fi
echo "$IMAGE: $health"

actual_caps="$(printf '%s' "$health" | python3 -c 'import json,sys; print(",".join(json.load(sys.stdin)["capabilities"]))')"
if [ "$actual_caps" != "$CAPABILITIES" ]; then
  echo "::error::$IMAGE: capabilities are '$actual_caps', expected '$CAPABILITIES'"
  exit 1
fi
if [ -n "$VERSION" ]; then
  actual_version="$(printf '%s' "$health" | python3 -c 'import json,sys; print(json.load(sys.stdin)["version"])')"
  if [ "$actual_version" != "$VERSION" ]; then
    echo "::error::$IMAGE: sandboxd reports version '$actual_version', expected '$VERSION'"
    exit 1
  fi
fi
status="$(curl -s -o /dev/null -w '%{http_code}' "$url")"
if [ "$status" != 401 ]; then
  echo "::error::$IMAGE: /v1/health without the token answered $status, expected 401"
  exit 1
fi
user="$(docker exec "$id" whoami)"
if [ "$user" != agent ]; then
  echo "::error::$IMAGE: runs as '$user', expected 'agent'"
  exit 1
fi
echo "$IMAGE: smoke test passed"
