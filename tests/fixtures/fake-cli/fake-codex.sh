#!/usr/bin/env bash
# A stand-in for the Codex CLI in tests (spec 08 EH-04/EH-10). It never contacts OpenAI and needs no account.
# Installed as `codex` on the sandbox's PATH, it answers what otomo runs:
#   codex --version                 prints a version
#   codex login --device-auth       "signs in": writes a placeholder auth file (no real credentials)
#   codex exec --json ... -         reads the message from stdin, then replays a transcript to stdout
# The transcript is ${FAKE_CLI_DIR:-~/.fake-cli}/codex.jsonl (a built-in one when missing): JSON lines are printed as
# they are; '#sleep <seconds>' and '#exit <code>' are directives, other lines starting with '#' are skipped.
set -euo pipefail

dir="${FAKE_CLI_DIR:-$HOME/.fake-cli}"

case "${1:-}" in
  --version|-V) echo "codex-cli 0.177.4"; exit 0 ;;
  login)
    echo "Fake Codex sign-in: no account is used."
    mkdir -p "$HOME/.codex"
    printf '{"fake":true}\n' > "$HOME/.codex/auth.json"
    chmod 600 "$HOME/.codex/auth.json"
    echo "Signed in."
    exit 0 ;;
  exec) ;;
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
