# Claude Code transcripts (hand-written)

These stream-JSON transcripts are **written by hand** from the documented output of Claude Code in print mode
(`claude -p --output-format stream-json --input-format stream-json --verbose`), checked against Claude Code **2.1.346**
(`claude --help`) and the Claude Code headless / Agent SDK documentation (message types `system`, `assistant`, `user`,
`result`, `stream_event`). They were **not recorded** from a real CLI: CI and the implementers have no vendor accounts
(spec 08 §10). When a live run (see `docs/specs/08-external-harness/manual-checklist.md`) shows a different shape, add a
transcript for it and update the adapter.

One JSON object per line; lines that are not JSON stand for stray output. `*.golden.txt` is what
`ClaudeCodeAdapter.Map` makes of each transcript (`ExternalAdapterGoldenTests`; `OTOMO_UPDATE_GOLDEN=1` rewrites them).

| File | Covers |
|---|---|
| `session.jsonl` | init, thinking, text, a `Bash` tool call and its result, a `TodoWrite` plan, an unknown event type, partial-message events, a non-JSON line, and a `result` with usage and `total_cost_usd` |
| `error.jsonl` | an assistant message with an `error` field, a failed tool result, and a `result` with `is_error` and `errors` |
| `images.jsonl` | tool results with images: a base64 block followed by the file Claude Code kept it in (the shape of issue 33), only the file, and an image without data |

Spec 28 (limits):

| File | Covers |
|---|---|
| `limits.jsonl` | **recorded** `rate_limit_event` of Claude Code 2.1.346 (IDs replaced), plus a hand-written `allowed_warning` event for a model window |
| `limit-reached.jsonl` | a `rejected` five-hour window and the error result (the result text is hand-written) |
| `usage.txt` | **recorded** answer of `claude -p /usage` (the limit lines only) |
