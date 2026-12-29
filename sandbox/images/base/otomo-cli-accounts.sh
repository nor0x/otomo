# CLI accounts mounted into this sandbox (spec 28 §6.5): their CLIs on PATH after the agent's own, and, in interactive
# shells only, Claude Code's account token, so `claude` works in the agent's terminal.
for otomo_account in /otomo/accounts/claude-code /otomo/accounts/codex; do
  if [ -d "$otomo_account/cli/bin" ]; then PATH="$PATH:$otomo_account/cli/bin"; fi
done
unset otomo_account
case $- in
  *i*)
    if [ -z "${CLAUDE_CODE_OAUTH_TOKEN:-}" ] && [ -r /otomo/accounts/claude-code/oauth-token ]; then
      CLAUDE_CODE_OAUTH_TOKEN="$(cat /otomo/accounts/claude-code/oauth-token)"
      export CLAUDE_CODE_OAUTH_TOKEN
    fi
    ;;
esac
# otomo is the only thing that changes an account's CLI version (spec 28 §6.12): Claude Code's own updater stays off.
export DISABLE_AUTOUPDATER=1
