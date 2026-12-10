# 17 — Orchestration & workspace status

## 1. Goal & scope

Make the workspace aware of its agents: collect live status, let agents ask about other agents, delegate work to them (subagents), run commands in another agent's sandbox when allowed, and — when the user enables it — change the workspace itself (create agents, jobs, skills, layout) through approval-gated workspace-control tools.

**In scope:** the agent status registry and workspace status API/events, `get_agent_status`, `delegate_to_agent` (wait and async), child runs and threads, depth and cycle limits, `exec_in_agent_sandbox`, workspace-control tools (also served by the otomo MCP server), and the workspace overview UI.

**Out of scope:** multi-step workflow engines (graphs of agents); Microsoft Agent Framework orchestration patterns may be evaluated later behind these tools (D3).

## 2. Depends on

- 05 (`Delegation`, `WorkspaceControl` settings), 06 (runtime, sleeping tools, projections), 07 (children/signals), 09 (sandbox sessions), 13 (otomo MCP server), 15 (approvals).

## 3. Concepts

- **Agent status** (`AgentStatus`, projected in `AgentRuntimeState` by spec 06 §6.5).
- **Delegation**: a parent run starts a **child run** on another agent in a new child thread (`Origin = Delegation`, `ParentThreadId`). `Mode = Wait` sleeps until the child finishes and returns its final answer; `Async` returns immediately with IDs.
- **Workspace control**: tools that change otomo's configuration. Always approval-gated when called by an agent (D16).

## 4. Data model

No new tables. Uses `AgentRuntimeState`, `Run.ParentRunId`, `AgentThread.ParentThreadId`. Delegation depth is computed by walking `ParentRunId` (max `Delegation.MaxDepth`, hard cap 5).

## 5. Contracts

### 5.1 Endpoints

| Method & path | Notes |
|---|---|
| `GET /api/workspace/status` | `{ agents: AgentSummaryDto[] (with status, active runs, pending inputs, sandbox status, current activity), runningRuns: RunDto[], pendingInputCount, jobs: { nextRuns[] }, sandboxEngine }` — one call for the overview page; then kept live by events |

`AgentSummaryDto.currentActivity`: short text derived from the latest entry of an active run (e.g. "Running shell: npm test", "Waiting for approval", "Thinking…").

### 5.2 Agent-facing tools

| Tool | Args | Risk | Notes |
|---|---|---|---|
| `get_agent_status` | `{ agent?: slug }` | ReadOnly | omitted → list all delegatable agents with name, slug, description, status |
| `delegate_to_agent` | `{ agent: slug, task: string, mode: "wait" \| "async", attachments?: sandboxPath[] }` | External | sleeping tool in `wait` mode; result = child's final assistant message + artifact refs |
| `get_delegation_result` | `{ runId }` | ReadOnly | for `async` delegations: status and result if finished |
| `exec_in_agent_sandbox` | `{ agent: slug, command, timeoutSeconds? }` | Destructive | requires `Delegation.Enabled` and the target in `AllowedAgentIds` (explicitly, not "any"); always asks |

Tool descriptions list the delegatable agents (slug + description) so the model can choose.

### 5.3 Workspace-control tools (`ToolSource.Workspace`)
Available to agents with `WorkspaceControl.Enabled`, and to user identities on `/mcp` (spec 13). For agents, every call requires approval (spec 15 §6.1 rule 2).

| Tool | Effect |
|---|---|
| `list_agents`, `get_agent_config` | read |
| `create_agent` | `{ name, description, config (partial, defaults applied), templateKey? }` |
| `update_agent_config` | `{ agent, patch (JSON merge patch on AgentConfig), changeNote }` — new version |
| `list_jobs`, `create_job`, `update_job`, `set_job_enabled` | jobs |
| `create_skill`, `update_skill_file` | skills (spec 12) |
| `list_knowledge_bases`, `create_knowledge_base` | knowledge |
| `get_layout`, `update_layout` | UI layout (spec 20) |
| `send_message` | `{ agent, text, threadId? }` — start work on another agent without waiting (like a user message, `Origin = Delegation`) |

Not available to agents at all: secrets, provider connections, devices, deleting anything, changing approval policies of the calling agent itself (`update_agent_config` rejects patches to the caller's own `Approval` and `WorkspaceControl` sections).

## 6. Behavior

### 6.1 Status registry
`AgentRuntimeState` is updated by run/input projections (spec 06/15) and sandbox status changes (spec 09). Every change emits `agent.status` on the workspace topic. `currentActivity` is computed in the projection from the last entry type and tool name, and included in `agent.status`.

### 6.2 Delegation flow
1. Validate: delegation enabled; target allowed, enabled, not archived; depth < `MaxDepth`; no cycle (target is not an ancestor in the run chain).
2. Create a child thread on the target (`Origin = Delegation`, `ParentThreadId`, title "From <parent agent>: <task, 60 chars>").
3. Submit `delegation.prompt` with `requestId = deleg:<toolCallId>` (idempotent on rerun) and the parent run ID; the router starts the child `RunTask` with `ParentRunId`. The submission text includes: the task, who delegated, and "Your final answer is returned to the delegating agent."
4. Attachments: files are copied from the parent's sandbox to the child's sandbox under `workspace/from-<parent-slug>/`.
5. Append a `delegation` entry in the parent thread (shows a link card in the UI).
6. `wait` mode: the tool task sleeps on the child run's completion signal (the router registers the child run task as a child of the tool task so `durable.child` fires). On wake: result = final assistant text (truncated to 20,000 characters) + list of published artifacts. Child failure → tool error with the child's error.
7. `async` mode: returns `{ runId, threadId }` immediately.
8. Cancelling the parent run cancels `wait`-mode children (harness recursive cancel); `async` children keep running.
9. Input requests raised by children appear in the inbox like any other (labelled with the child agent and "delegated by <parent>").

### 6.3 Cross-agent sandbox exec
Runs `ExecAsync` on the target agent's sandbox session; the approval card clearly names both agents; result as `shell`.

## 7. UI

- **Workspace overview** (home page, spec 19): grid of agent cards (avatar, name, status dot, current activity, pending inputs badge, sandbox state, last activity, quick actions: open chat, new thread, stop all runs); a "Running now" list; inbox summary; upcoming jobs.
- Delegation entries render as cards linking to the child thread; child threads show a breadcrumb back to the parent.
- Agent editor → Delegation & workspace control (spec 05).

## 8. Configuration & security

- Delegation and workspace control are off by default.
- Workspace-control calls from agents always require approval, regardless of approval mode, and the approval card shows the full patch.
- An agent can never raise its own permissions (§5.3).
- Hard caps: depth 5, max 10 concurrent child runs per parent run.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| OR-01 | `currentActivity` projection + `agent.status` events + `GET /api/workspace/status` | Integration test with a scripted run shows activity changes |
| OR-02 | `get_agent_status` tool | Lists only delegatable agents |
| OR-03 | `delegate_to_agent` wait/async with child threads, idempotency, depth/cycle checks, attachment copy | Tests: wait returns the child's answer; cycle A→B→A rejected; rerun of the tool phase does not start a second child |
| OR-04 | `get_delegation_result`, cancellation semantics | Cancel parent → wait-mode child cancelled, async child continues |
| OR-05 | `exec_in_agent_sandbox` with explicit allowlist | Denied unless target listed explicitly |
| OR-06 | Workspace-control tools + self-escalation guard; expose via `/mcp` for user identity | Test: agent patching its own `Approval` → rejected; user identity can call without approval |
| OR-07 | Workspace overview UI + delegation cards + breadcrumbs | Playwright with two agents and a delegation |

## 10. Tests

- Multi-agent scenario test with `FakeChatClient` scripts for parent and child.
- Restart during a `wait` delegation: parent resumes when the child completes.

## 11. Open questions / later

- Declarative workflows (DAGs of agents) built on durable tasks.
- Agent teams in a shared group chat with @mentions (Rakazo-style), building on `send_message`.
