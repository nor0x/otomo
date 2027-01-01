#!/usr/bin/env bash
# The external CLIs' newest releases against the versions otomo's adapters were tested with (spec 28 §6.15, CA-21).
#
# For each CLI: the npm registry's `latest` (or PyPI's newest final release that is not yanked, for CLIs installed by uv,
# spec 33 §6.5), installed side by side with the CLI account helper (the same smoke test as
# an update: --version names the version, the help lists every flag the adapter passes), compared with the adapter's
# TestedVersions.Max. Writes a Markdown report per CLI to $OUT (default: a temp folder) and prints one line each:
#   <slug> <latest> <tested> <newer|same> <ok|smoke_failed|install_failed>
# Exits 1 when an install or smoke test failed. No credentials are used and no model is called.
#
# usage: scripts/cli-compat.sh [--out <dir>]
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT=""
while [ $# -gt 0 ]; do
  case "$1" in
    --out) OUT="$2"; shift 2 ;;
    *) echo "unknown argument: $1" >&2; exit 2 ;;
  esac
done
OUT="${OUT:-$(mktemp -d)}"
mkdir -p "$OUT"
HELPER="$ROOT/sandbox/images/base/otomo-cli-account"
CLIS_ROOT="$(mktemp -d)"
trap 'rm -rf "$CLIS_ROOT"' EXIT

# The adapter's TestedVersions.Max: the second argument of `TestedVersions { get; } = new("<min>", "<max>")`.
tested_max() {
  sed -n 's/.*TestedVersions { get; } = new("[^"]*", *"\([^"]*\)").*/\1/p' "$ROOT/src/Otomo.ExternalHarness/$1"
}

# PyPI's newest final release of $1 with a file that is not yanked (the rule of the server's release check).
pypi_latest() {
  curl -fsSL "${OTOMO_PYPI_URL:-https://pypi.org/pypi/}${1}/json" | python3 -I -c '
import json, re, sys
releases = json.load(sys.stdin).get("releases") or {}
final = [v for v, files in releases.items()
         if re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", v) and any(not f.get("yanked") for f in files)]
print(max(final, key=lambda v: tuple(int(p) for p in v.split("."))) if final else "")
'
}

# Whether $2 is newer than $1 (version sort; npm's latest has no pre-release part).
newer() {
  [ "$1" != "$2" ] && [ "$(printf '%s\n%s\n' "$1" "$2" | sort -V | tail -n 1)" = "$2" ]
}

failed=0
check() {
  local slug="$1" title="$2" package="$3" adapter="$4" changelog="$5" index="${6:-npm}"
  local tested latest result answer newer_than
  tested="$(tested_max "$adapter")"
  if [ "$index" = pypi ]; then
    latest="$(pypi_latest "$package" 2>/dev/null || true)"
  else
    latest="$(npm view "$package@latest" version 2>/dev/null || true)"
  fi
  if [ -z "$tested" ] || [ -z "$latest" ]; then
    echo "could not read the tested ($tested) or latest ($latest) version of $package" >&2
    exit 2
  fi
  newer_than=same
  newer "$tested" "$latest" && newer_than=newer
  # The helper prints npm's output, then one JSON line; it exits 1 with {"error":{"code":…}} on failure.
  set +e
  answer="$(OTOMO_CLI_ACCOUNTS_ROOT="$CLIS_ROOT" python3 -I "$HELPER" install "$slug" "$latest" 2>&1)"
  local code=$?
  set -e
  result=ok
  if [ $code -ne 0 ]; then
    result=install_failed
    case "$answer" in *'"smoke_test_failed"'*) result=smoke_failed ;; esac
    failed=1
  fi
  {
    echo "## $title $latest"
    echo
    echo "| | |"
    echo "|---|---|"
    if [ "$index" = pypi ]; then echo "| PyPI newest release | $latest |"; else echo "| npm \`latest\` | $latest |"; fi
    echo "| Tested by otomo (\`TestedVersions.Max\`) | $tested |"
    echo "| Side-by-side install and smoke test | $result |"
    echo
    if [ "$newer_than" = newer ]; then
      echo "$title $latest is newer than the version otomo's adapter was tested with. To mark it tested: run an agent"
      echo "with it, record new golden transcripts if its events changed (\`tests/Otomo.Runtime.Tests/ExternalAdapterGoldenTests.cs\`),"
      echo "and raise \`TestedVersions\` in \`src/Otomo.ExternalHarness/$adapter\` (spec 28 §6.12)."
      echo
    fi
    echo "Release notes: $changelog"
    echo
    echo "<details><summary>Helper output</summary>"
    echo
    echo '```'
    printf '%s\n' "$answer" | tail -n 40
    echo '```'
    echo
    echo "</details>"
  } > "$OUT/$slug.md"
  echo "$slug $latest $tested $newer_than $result"
}

check claude-code "Claude Code" "@anthropic-ai/claude-code" ClaudeCodeAdapter.cs "https://github.com/anthropics/claude-code/blob/main/CHANGELOG.md"
check codex "Codex CLI" "@openai/codex" CodexAdapter.cs "https://github.com/openai/codex/releases"
exit $failed
