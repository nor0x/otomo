# Spec 08 — manual checklist with the real CLIs

CI has no vendor accounts, so these checks run by hand against the real Claude Code and Codex CLIs, with the tester's own
subscription or API key. Automated tests cover the same flows with the fake CLIs in `tests/fixtures/fake-cli/` and the
hand-written transcripts in `tests/fixtures/claude-code/` and `tests/fixtures/codex/`.

Record the date, the otomo commit and the CLI versions (`claude --version`, `codex --version`) with each pass. When a
check fails because the CLI changed (flags, events, the permission prompt contract), update spec 08 §5 and §9.1.

## Setup

1. Start otomo with Docker sandboxes: `./scripts/dev.sh`.
2. Create an agent from the **Claude Code** template (and one with the Codex CLI). The sandbox must be on.
3. The editor shows the terms-of-service notice; acknowledge it. Reload: it stays acknowledged.

## Install and sign-in (EH-02, EH-03)

- [ ] The status card says **Not installed**. Click **Install**: the npm output streams; the card then shows the version.
- [ ] The card says **Not signed in**. Click **Sign in**: a terminal opens running `claude auth login` (Codex: `codex login --device-auth`).
- [ ] Complete the vendor's login in the terminal. When the login command ends and the terminal closes, the card shows
      **Signed in** without pressing "Check status".
- [ ] Server logs, the diagnostics bundle and `/api/agents/{id}/external-cli` contain no token or credential content.
- [ ] `docker exec` into the sandbox: the credential file (`~/.claude/.credentials.json`, `~/.codex/auth.json`) is
      unchanged by otomo (otomo only checks that it exists).
- [ ] Switch the agent to **API key** auth with a secret: the editor warns; a run works; `ps e` inside the sandbox shows the
      key only in the CLI process's environment, not in the sandbox's other processes or `~/.bashrc`.

## Runs (EH-04 – EH-07, EH-09)

- [ ] Send "List the files in the workspace and write hello.txt". The thread shows text, the CLI's tool calls (`cli.Bash`,
      `cli.Write`, Codex: `cli.command_execution`, `cli.file_change`) with results, and a final answer.
- [ ] Reasoning/thinking appears folded in the assistant message when the CLI reports it.
- [ ] Codex: a multi-step task shows the plan card from `todo_list`.
- [ ] The run's trace and `/usage` show one usage row with model `claude-code:<model>` / `codex:<model>`; Claude Code shows
      the reported cost.
- [ ] Send a second message: the CLI resumes the same session (it remembers the first message).
- [ ] Send a message while a run is busy: it is queued and runs afterwards.
- [ ] Restart the otomo server during a long run: after restart the thread continues without duplicated entries and no
      second CLI process starts (`ps` in the sandbox).
- [ ] Cancel a long run: the CLI process ends (SIGINT, then SIGKILL after 10 s) and the run shows **Cancelled**.
- [ ] A skill enabled on the agent exists under `~/.claude/skills/<name>/SKILL.md` (Codex: `~/.agents/skills/<name>/`) and
      the CLI can use it.
- [ ] Ask the CLI to publish a file as an artifact: it calls the otomo MCP server's `publish_artifact` and the artifact appears.

## Approvals (EH-08, Claude Code)

- [ ] With permission mode **Ask otomo**, ask for a shell command: an approval card appears in the thread; **Approve**
      runs it, **Deny** makes the CLI report the denial.
- [ ] Codex with **Ask otomo** shows the notice that Codex runs without per-tool approvals (accept-edits semantics).

## Terminal fallback (EH-10)

- [ ] **Open in terminal** in the thread header opens `claude --resume <session>` (Codex: `codex resume <session>`) and the
      notice says work there is not mirrored into the thread.
