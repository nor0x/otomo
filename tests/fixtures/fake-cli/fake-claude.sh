#!/usr/bin/env bash
# A stand-in for Claude Code in tests (spec 08 EH-04/EH-08/EH-10). It never contacts Anthropic and needs no account.
# Installed as `claude` on the sandbox's PATH, it answers what otomo runs:
#   claude --version             prints a version (${FAKE_CLI_VERSION:-2.1.346})
#   claude --help                lists the flags otomo's adapter passes (only --version with FAKE_CLI_HELP=broken)
#   claude auth login            "signs in": writes a placeholder credential file (no real credentials)
#   claude setup-token           prints a placeholder long-lived token (spec 28: the account helper captures it)
#   claude -p /usage ...         prints the plan usage as a result; an error without CLAUDE_CODE_OAUTH_TOKEN
#   claude -p ... [--mcp-config f] reads the message from stdin, then replays a transcript to stdout
# The transcript is ${FAKE_CLI_DIR:-~/.fake-cli}/claude.jsonl (a built-in one when missing): JSON lines are printed as
# they are, and lines starting with '#' are directives:
#   #sleep <seconds>
#   #exit <code>                                 (stderr gets "fake-claude: exit <code>")
#   #permission <tool_use_id> <tool> <json>      calls otomo's permission_prompt tool through the MCP config and waits;
#                                                when denied, prints a tool_result error and skips to the next #resume
#   #resume                                      end of the lines a denial skips
set -euo pipefail

dir="${FAKE_CLI_DIR:-$HOME/.fake-cli}"
version="${FAKE_CLI_VERSION:-2.1.346} (Claude Code)"

case "${1:-}" in
  --version|-v) echo "$version"; exit 0 ;;
  --help|-h)
    echo "Usage: claude [options] [command] [prompt]"
    if [[ "${FAKE_CLI_HELP:-}" == "broken" ]]; then echo "  -v, --version"; exit 0; fi
    printf '  %s\n' "-p, --print" "--output-format <format>" "--input-format <format>" "-r, --resume [value]" \
      "--model <model>" "--mcp-config <configs...>" "--permission-mode <mode>" "--allowedTools, --allowed-tools <tools...>" \
      "-v, --version"
    exit 0 ;;
  auth)
    if [[ "${2:-}" == "login" ]]; then
      echo "Fake Claude Code sign-in: no account is used."
      mkdir -p "$HOME/.claude"
      printf '{"fake":true}\n' > "$HOME/.claude/.credentials.json"
      chmod 600 "$HOME/.claude/.credentials.json"
      echo "Signed in."
      exit 0
    fi
    echo "usage: claude auth login" >&2; exit 2 ;;
esac

case "${1:-}" in
  setup-token)
    echo "Fake Claude Code setup-token: no account is used."
    echo "Your OAuth token (valid for 1 year):"
    echo
    echo "sk-ant-oat01-fakefakefakefakefakefakefakefakefakefakefakefake-placeholder_0"
    echo
    echo "Store this token securely."
    exit 0 ;;
esac
for arg in "$@"; do
  if [[ "$arg" == "/usage" ]]; then
    if [[ -z "${CLAUDE_CODE_OAUTH_TOKEN:-}" ]]; then
      echo '{"type":"result","subtype":"success","is_error":true,"result":"Not logged in","session_id":"fake-usage"}'
      exit 1
    fi
    printf '%s\n' '{"type":"result","subtype":"success","is_error":false,"result":"Current session: 21% used · resets 11:40pm (UTC)\nCurrent week (all models): 4% used · resets Dec 25, 9am (UTC)","session_id":"fake-usage","total_cost_usd":0}'
    exit 0
  fi
done

mcp_config=""
session="fake-claude-session"
while [[ $# -gt 0 ]]; do
  case "$1" in
    --mcp-config) mcp_config="$2"; shift 2 ;;
    --resume) session="$2"; shift 2 ;;
    *) shift ;;
  esac
done

# The message (stream-json) arrives on stdin; otomo closes it after writing.
cat > /dev/null || true

permission() { # <tool_use_id> <tool> <json-input>  → prints allow|deny<TAB>message
  python3 -I - "$mcp_config" "$1" "$2" "$3" <<'PY'
import json, sys, urllib.request
config, use_id, tool, tool_input = sys.argv[1:5]
server = json.load(open(config))["mcpServers"]["otomo"]
url, headers = server["url"], dict(server.get("headers", {}))
session = None
def post(body):
    global session
    h = {**headers, "Content-Type": "application/json", "Accept": "application/json, text/event-stream"}
    if session:
        h["Mcp-Session-Id"] = session
    with urllib.request.urlopen(urllib.request.Request(url, json.dumps(body).encode(), h), timeout=3600) as r:
        session = r.headers.get("Mcp-Session-Id") or session
        text = r.read().decode()
    if "id" not in body:
        return None
    for line in text.splitlines():
        line = line[5:].strip() if line.startswith("data:") else line.strip()
        if line.startswith("{"):
            message = json.loads(line)
            if message.get("id") == body["id"]:
                return message
    raise SystemExit("no answer from otomo: " + text[:200])
post({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "fake-claude", "version": "1"}}})
post({"jsonrpc": "2.0", "method": "notifications/initialized"})
answer = post({"jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": {"name": "permission_prompt", "arguments": {"tool_name": tool, "input": json.loads(tool_input), "tool_use_id": use_id}}})
# Like Claude Code: exactly one text block and no structured content, or the prompt fails.
result = answer["result"]
if "structuredContent" in result or len(result.get("content", [])) != 1 or result["content"][0].get("type") != "text":
    raise SystemExit("Permission prompt tool returned an invalid result: " + json.dumps(result)[:200])
decision = json.loads(result["content"][0]["text"])
print(decision["behavior"] + "\t" + decision.get("message", ""))
PY
}

transcript="$dir/claude.jsonl"
if [[ ! -f "$transcript" ]]; then
  transcript=$(mktemp)
  cat > "$transcript" <<JSON
{"type":"system","subtype":"init","cwd":"$PWD","session_id":"$session","tools":["Bash","Read"],"model":"claude-fake","permissionMode":"default","apiKeySource":"none"}
{"type":"assistant","message":{"id":"msg_fake_1","type":"message","role":"assistant","model":"claude-fake","content":[{"type":"text","text":"Hello from the fake Claude Code. No model was called."}],"stop_reason":"end_turn","usage":{"input_tokens":10,"output_tokens":12}},"session_id":"$session"}
{"type":"result","subtype":"success","is_error":false,"duration_ms":10,"num_turns":1,"result":"Hello from the fake Claude Code.","session_id":"$session","total_cost_usd":0,"usage":{"input_tokens":10,"output_tokens":12}}
JSON
fi

skipping=0
while IFS= read -r line || [[ -n "$line" ]]; do
  if [[ "$line" == "#resume" ]]; then skipping=0; continue; fi
  if [[ $skipping -eq 1 ]]; then continue; fi
  case "$line" in
    "#sleep "*) sleep "${line#\#sleep }" ;;
    "#exit "*) code="${line#\#exit }"; echo "fake-claude: exit $code" >&2; exit "$code" ;;
    "#permission "*)
      read -r _ use_id tool tool_input <<< "$line"
      IFS=$'\t' read -r behavior message < <(permission "$use_id" "$tool" "$tool_input")
      if [[ "$behavior" != "allow" ]]; then
        python3 -I -c 'import json,sys; print(json.dumps({"type":"user","message":{"role":"user","content":[{"tool_use_id":sys.argv[1],"type":"tool_result","content":sys.argv[2],"is_error":True}]},"session_id":sys.argv[3]}))' \
          "$use_id" "${message:-denied}" "$session"
        skipping=1
      fi ;;
    "#"*|"") ;;
    *) printf '%s\n' "$line" ;;
  esac
done < "$transcript"
