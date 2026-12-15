# Fake CLIs

`fake-claude.sh` and `fake-codex.sh` stand in for Claude Code and the Codex CLI in tests (spec 08). They never contact
a vendor, need no account and hold no credentials: `auth login` / `login` only write a placeholder file so the status
check (which only stats the file) sees a signed-in CLI.

Installed as `claude` / `codex` in `~/.local/bin` of a sandbox, they replay a transcript from
`${FAKE_CLI_DIR:-~/.fake-cli}/claude.jsonl` or `codex.jsonl` (a short built-in one when missing). See the comment at the
top of each script for the directives (`#sleep`, `#exit`, and for fake-claude `#permission`, which calls otomo's
`permission_prompt` MCP tool through the host bridge and waits for the user's answer).

Used by the Docker-backed tests in `tests/Otomo.Server.Tests/ExternalCliDockerTests.cs`. The Playwright tests use the
fake sandbox, which replays the same transcripts in process (`FakeSandboxSession`).
