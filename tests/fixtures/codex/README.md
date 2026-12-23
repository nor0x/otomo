# Codex CLI transcripts (hand-written)

These JSONL transcripts are **written by hand** from the documented output of `codex exec --json`, checked against
Codex CLI **0.177.4** (the latest stable release when spec 08 was implemented; non-interactive mode documentation:
events `thread.started`, `turn.started`, `item.started` / `item.updated` / `item.completed`, `turn.completed`,
`turn.failed`, `error`; item types `agent_message`, `reasoning`, `command_execution`, `file_change`, `mcp_tool_call`,
`web_search`, `todo_list`, `error`). Field names inside items follow the codex-rs `exec` event types where the
documentation does not list them. They were **not recorded** from a real CLI: CI and the implementers have no vendor
accounts (spec 08 §10). When a live run (see `docs/specs/08-external-harness/manual-checklist.md`) shows a different
shape, add a transcript for it and update the adapter.

`*.golden.txt` is what `CodexAdapter.Map` makes of each transcript (`ExternalAdapterGoldenTests`;
`OTOMO_UPDATE_GOLDEN=1` rewrites them).

| File | Covers |
|---|---|
| `session.jsonl` | thread start, reasoning, a command with its output, a todo list that changes, a file change, an MCP tool call, a web search, the answer, an unknown event and an unknown item type, a non-JSON line, and `turn.completed` with usage |
| `error.jsonl` | a failed command, an `error` event and `turn.failed` |
| `images.jsonl` | an MCP tool call whose result has an image block |

Spec 28 (limits), written from the Codex source (`openai/codex` `ff4ed7f`):

| File | Covers |
|---|---|
| `rollout.jsonl` | a session log with two `token_count` events carrying `rate_limits` |
| `app-server-limits.jsonl` | answers of `codex app-server` to `initialize` (id 0), `account/read` (id 1) and `account/rateLimits/read` (id 2) |
| `limit-reached.jsonl` | a turn that fails with "You’ve hit your usage limit" |
