#!/usr/bin/env bash
# A stand-in for the Codex CLI in tests (spec 08 EH-04/EH-10). It never contacts OpenAI and needs no account.
# Installed as `codex` on the sandbox's PATH, it answers what otomo runs:
#   codex --version                 prints a version (${FAKE_CLI_VERSION:-0.177.4})
#   codex exec --help               lists the flags otomo's adapter passes (none with FAKE_CLI_HELP=broken)
#   codex login --device-auth       "signs in": writes a placeholder auth file (no real credentials)
#   codex login status              exit 0 when signed in, 1 otherwise; codex logout removes the file
#   codex app-server                answers initialize, account/read and account/rateLimits/read (JSON lines)
# The auth file is $CODEX_HOME/auth.json (~/.codex when unset).
#   codex exec --json ... -         reads the message from stdin, then replays a transcript to stdout
# The transcript is ${FAKE_CLI_DIR:-~/.fake-cli}/codex.jsonl (a built-in one when missing): JSON lines are printed as
# they are; '#sleep <seconds>' and '#exit <code>' are directives, other lines starting with '#' are skipped.
set -euo pipefail

dir="${FAKE_CLI_DIR:-$HOME/.fake-cli}"
codex_home="${CODEX_HOME:-$HOME/.codex}"

case "${1:-}" in
  --version|-V) echo "codex-cli ${FAKE_CLI_VERSION:-0.177.4}"; exit 0 ;;
  exec)
    if [[ "${2:-}" == "--help" ]]; then
      echo "Usage: codex exec [OPTIONS] [PROMPT]"
      if [[ "${FAKE_CLI_HELP:-}" == "broken" ]]; then exit 0; fi
      printf '  %s\n' "-c, --config <key=value>" "-m, --model <MODEL>" "-s, --sandbox <SANDBOX_MODE>" "--skip-git-repo-check" "--json"
      exit 0
    fi ;;
  login)
    if [[ "${2:-}" == "status" ]]; then
      if [[ -f "$codex_home/auth.json" ]]; then echo "Logged in using ChatGPT"; exit 0; fi
      echo "Not logged in"; exit 1
    fi
    echo "Fake Codex sign-in: no account is used."
    mkdir -p "$codex_home"
    printf '{"fake":true}\n' > "$codex_home/auth.json"
    chmod 600 "$codex_home/auth.json"
    echo "Signed in."
    exit 0 ;;
  logout) rm -f "$codex_home/auth.json"; echo "Logged out"; exit 0 ;;
  app-server)
    while IFS= read -r line; do
      case "$line" in
        *'"id":0'*|*'"id": 0'*) echo '{"id":0,"result":{"userAgent":"fake-codex/0.177.4"}}' ;;
        *'"account/read"'*) echo '{"id":1,"result":{"account":{"type":"chatgpt","email":"fake@example.invalid","planType":"plus"},"requiresOpenaiAuth":true}}' ;;
        *'"account/rateLimits/read"'*)
          echo '{"id":2,"result":{"rateLimits":{"primary":{"usedPercent":12,"windowDurationMins":300,"resetsAt":1893456000},"secondary":{"usedPercent":40,"windowDurationMins":10080,"resetsAt":1893801600}}}}' ;;
      esac
    done
    exit 0 ;;
  *) echo "usage: codex exec --json -" >&2; exit 2 ;;
esac

thread="fake-codex-thread"
args=("$@")
for ((i = 0; i < ${#args[@]}; i++)); do
  if [[ "${args[$i]}" == "resume" && $((i + 1)) -lt ${#args[@]} ]]; then thread="${args[$((i + 1))]}"; fi
done

cat > /dev/null || true

transcript="$dir/codex.jsonl"
if [[ ! -f "$transcript" ]]; then
  transcript=$(mktemp)
  cat > "$transcript" <<JSON
{"type":"thread.started","thread_id":"$thread"}
{"type":"turn.started"}
{"type":"item.completed","item":{"id":"item_0","type":"agent_message","text":"Hello from the fake Codex. No model was called."}}
{"type":"turn.completed","usage":{"input_tokens":10,"cached_input_tokens":0,"output_tokens":12}}
JSON
fi

while IFS= read -r line || [[ -n "$line" ]]; do
  case "$line" in
    "#sleep "*) sleep "${line#\#sleep }" ;;
    "#exit "*) code="${line#\#exit }"; echo "fake-codex: exit $code" >&2; exit "$code" ;;
    "#"*|"") ;;
    *) printf '%s\n' "$line" ;;
  esac
done < "$transcript"
