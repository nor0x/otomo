# CA-01 spike: credential links and limit sources

Done on 2026-12-20 with Claude Code **2.1.346** (installed on the development machine, signed in with a Claude
subscription) and the Codex CLI source at `openai/codex` `ff4ed7f` (2026-12-20; no Codex binary or ChatGPT account was
available). Decision **D82** records the outcome. What could not be checked live is listed at the end and belongs to the
manual checklist (CA-12).

## Claude Code

| Question | Finding | How |
|---|---|---|
| Unattended sign-in | `claude setup-token` makes a long-lived token for a subscription ("Set up a long-lived authentication token (requires Claude subscription)"); Claude Code itself tells users to "use `claude setup-token` and set CLAUDE_CODE_OAUTH_TOKEN for unattended jobs" when a normal login cannot be renewed. The token is used through `CLAUDE_CODE_OAUTH_TOKEN` and is never refreshed, so many sandboxes can use it at once without writing anything | strings of the 2.1.346 binary |
| Token lifetime | one year, as Anthropic's documentation states for `setup-token`; `CredentialExpiresAt` = sign-in + 365 days | documentation |
| Limits in runs | stream-JSON has `rate_limit_event` lines: `rate_limit_info.status` (`allowed`, `allowed_warning`, `rejected`), `rateLimitType`, `resetsAt` (Unix seconds), `overageStatus`, and `unifiedWindows` with **every** window: `{ "five_hour": { "utilization": 0.2, "resetsAt": …, "status": "allowed" }, "seven_day": { … } }` (utilization 0–1) | one minimal live run on Haiku; `tests/fixtures/claude-code/limits.jsonl` |
| Free limit check | **`claude -p /usage`** answers headless without a model call (`model: "<synthetic>"`, cost 0): `Current session: 21% used · 3h 21m of 5h · resets Dec 20, 11:40pm (Europe/Vienna)`, `Current week (all models): 8% used · … · resets Dec 27, 8am (…)`, `Current week (<model>): 0% used · resets …`. No minimal turn is needed; the check is free and may run automatically | live run; `tests/fixtures/claude-code/usage.txt` |
| Reached limit | `rate_limit_event` with `status: "rejected"` for the window, then an error result | live shape of the event; the result text of `limit-reached.jsonl` is hand-written |
| Rejected credentials | "Failed to authenticate", "OAuth token has expired", "Invalid API key", HTTP 401 in the error result | binary strings |

## Codex

| Question | Finding | Source |
|---|---|---|
| Sign-in | `codex login --device-auth` (prints a URL and a one-time code, "Successfully logged in" on stderr, exit 0); `codex login status` exits 0 when signed in, 1 when not; `codex logout` exists | `cli/src/login.rs`, `login/src/device_code_auth.rs` |
| `auth.json` behind a symlink | written to a temp file in the **resolved** target's folder and renamed onto the resolved target; symlinks (up to 40 hops) are followed and kept | `login/src/auth/storage.rs`, `storage_file.rs` |
| Concurrent refresh | commits lock `<resolved target>.lock` (`auth.json.lock` on the account volume, shared by every container), reload `auth.json` from disk before refreshing (another process may have refreshed already) and write rotated tokens only if the file still holds the tokens used (compare-and-swap). Refresh happens 5 minutes before the access token expires, or after 8 days without an expiry | `login/src/auth/manager.rs`, `storage_commit.rs` |
| Limits in runs | `codex exec --json` carries **no** rate limits. The session log `$CODEX_HOME/sessions/YYYY/MM/DD/rollout-<local time>-<thread id>.jsonl` (possibly `.jsonl.zst`) has `event_msg` lines with `payload.type = "token_count"` and `rate_limits.primary/secondary` (`used_percent` 0–100+, `window_minutes`, `resets_at` Unix seconds) | `exec/src/exec_events.rs`, `rollout/src/*`; `tests/fixtures/codex/rollout.jsonl` |
| Free limit check | `codex app-server` (stdio, one JSON object per line, no `"jsonrpc"` field): `initialize` with `clientInfo`, the notification `initialized`, then `account/read` (`account.planType`) and `account/rateLimits/read` (`rateLimits.primary/secondary`: `usedPercent`, `windowDurationMins`, `resetsAt`) | `app-server-protocol/src/protocol/*`; `tests/fixtures/codex/app-server-limits.jsonl` |
| Reached limit | `error` and `turn.failed` messages starting with "You’ve hit your usage limit" (U+2019), also "Quota exceeded" | `protocol/src/error.rs` |
| Rejected credentials | "Your access token could not be refreshed …", "unexpected status 401 Unauthorized" | `login/src/auth/manager.rs`, `protocol/src/error.rs` |

## Criteria of spec 28 §6.4

| Criterion | Claude Code (token in an env file) | Codex (`auth.json` link) |
|---|---|---|
| A run in an agent sandbox works with the link | passes by construction: the CLI reads `CLAUDE_CODE_OAUTH_TOKEN` | passes by construction: reads follow the link |
| The credential is never copied by otomo code outside the account volume | sandboxd sets the variable for one process; nothing is written | nothing is written by otomo; Codex writes onto the resolved target |
| Two sandboxes at once, across a refresh | no refresh exists | lock on the shared volume, reload before refresh, compare-and-swap on write |
| A new sign-in is picked up without a restart | the file is read at each process start | the link points at the account's file |

## Not checked live (CA-12's manual checklist)

- A real `claude setup-token` capture in the account sandbox's terminal, and the token's exact line wrapping.
- A Codex device sign-in in the account sandbox and two agent sandboxes refreshing at once.
- The exact text of Claude Code's error result when a window is `rejected`.
