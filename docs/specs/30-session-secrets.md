# 30 — Session secrets (asking the user for a secret during a run)

## 1. Goal & scope

Let an agent ask the user for a secret while it works, for example a GitHub token, a database password or an API key for a service. The user types it into a password card in the chat, and the agent can then **use** it without ever **seeing** it:

- **With a sandbox**, the secret is an environment variable of the agent's commands. It is passed per command and is never written into the container's environment or onto its volume.
- **Without a sandbox**, the secret is held **in the server's memory** only. The agent uses it through placeholders that the server fills in at the moment of use (`web_fetch` headers).

The value never enters model context, thread entries, the durable harness, the database, logs, traces, backups or exports. Tool output is scrubbed of it before anything stores or shows that output. A session secret belongs to one conversation and one agent, and it expires.

**In scope:**
- the `request_secret` tool (native agents, and external CLI agents through otomo's MCP server)
- the `Secret` kind of input request and its answer endpoint
- the in-memory session secret store
- delivery to `shell` and to external CLIs
- `{{secret:NAME}}` placeholders in `web_fetch` headers
- output redaction
- the context block that lists the available names
- the chat and inbox cards, and the thread's secret list
- tests and docs

**Out of scope:**
- Saving a session secret as a permanent workspace `Secret` (Settings → Secrets) — §11.
- The egress proxy with placeholders for sandboxes (spec 09 §11). This spec makes the v1 risk smaller but does not remove it (§8).
- Secrets for MCP servers, sandbox templates or provider connections. Those keep their own write-only fields (specs 04, 09, 13).
- Passing a session secret to a delegated child thread or a guest agent — §11.

## 2. Depends on

- 02 (`InputRequest`, `Secret` rules), 06 (tools, `ContextBuilder`, `shell`, `web_fetch`), 07 (sleeping tools, signals), 08 (CLI launch, environment of the CLI process), 09 (`ExecRequest.Env` / `EnvFiles`, sandbox launch), 13 (otomo MCP server), 15 (input requests, answering, inbox, notifications), 18 (log redaction), 19 (chat cards, composer drafts).
- Decisions: D3 (tools are durable tasks), D5 (keys stay in the server), D16 (nothing an agent reads answers an input request), D85 (CLI agents get otomo tools through the MCP server), and the new D87.

## 3. Concepts

Terms are in the glossary: **Session secret**, **Secret request**, **Session secret placeholder**, **Output redaction**.

- A **secret request** is an input request of kind `Secret`, created by `request_secret`. Like every input request, only an authenticated user can answer it (D16).
- A **session secret** is the value the user gave. It is keyed by `(threadId, agentId, name)` and lives only in the server process's memory. It ends on expiry, when the user forgets it, when the thread is deleted, or when the server restarts.
- The agent only ever knows the **name** (an environment variable name such as `GITHUB_TOKEN`), its expiry, and the hosts it may be sent to.

## 4. Data model

No new tables. Session secret values are never persisted.

```csharp
public enum InputRequestKind { Question, Approval, Secret }      // + Secret

public sealed record SessionSecretInfo(                           // what the agent, API and UI may see
    string Name, Guid ThreadId, Guid AgentId, Guid ProvidedByUserId,
    DateTimeOffset ProvidedAt, DateTimeOffset ExpiresAt, string[] AllowedHosts);
```

`InputRequest.Payload` for the new kind:

```ts
type SecretPayload = {
  kind: "Secret";
  name: string;                 // ^[A-Z][A-Z0-9_]{0,63}$, not a reserved name (§6.1)
  reason: string;               // markdown, ≤ 1,000 chars, written by the agent (untrusted, shown as such)
  allowedHosts: string[];       // hosts web_fetch may send it to; [] = not usable in web_fetch
  ttlMinutes: number;           // what the agent asked for; the user can choose another value
  replaces: boolean;            // a secret with this name exists and the agent asked to replace it
  source: "request_secret" | "bridge";
};
type SecretResponse = { provided: true; expiresAt: string } | { provided: false };   // never the value
```

`InputRequest.Response` stores only `SecretResponse`. The `input.response` thread entry, the `inputRequest.resolved` event and the durable `input.answer` signal carry the same shape. **The value is in none of them.**

Configuration (`Otomo:SessionSecrets`):

| Key | Default |
|---|---|
| `DefaultTtlMinutes` | 480 |
| `MaxTtlMinutes` | 1440 |
| `MaxValueBytes` | 16384 |
| `MaxPerThread` | 20 |
| `MinRedactableLength` | 8 |

## 5. Contracts

```csharp
public interface ISessionSecretStore            // singleton, memory only
{
    void Set(SessionSecretInfo info, ReadOnlySpan<byte> value);   // replaces a secret with the same key
    bool TryGet(Guid threadId, Guid agentId, string name, out SessionSecretValue value);
    IReadOnlyList<SessionSecretInfo> List(Guid threadId, Guid? agentId = null);
    bool Remove(Guid threadId, Guid agentId, string name);        // forget
    void RemoveThread(Guid threadId);                             // thread deleted
    IReadOnlyDictionary<string, string> EnvFor(Guid threadId, Guid agentId);   // name → value for one exec
}

public interface ISecretRedactor
{
    // Replaces every session secret value of the thread (and its encodings, §6.6) with [secret:NAME].
    string Redact(Guid threadId, string text);
    JsonElement Redact(Guid threadId, JsonElement json);
}
```

`SessionSecretValue` wraps a pinned `byte[]` that is zeroed when it is removed or expires. `ToString()` returns `[secret:NAME]`. It has no JSON converter, so it can't be serialized by accident.

### 5.1 `request_secret` tool

```json
{ "name": "GITHUB_TOKEN",
  "reason": "I need a token with `repo` scope to push the fix branch to github.com/acme/api.",
  "allowedHosts": ["api.github.com"],
  "ttlMinutes": 120,
  "replace": false }
```

| Field | Rules |
|---|---|
| `name` | required, `^[A-Z][A-Z0-9_]{0,63}$`, not reserved (§6.1) |
| `reason` | required, 1–1,000 chars |
| `allowedHosts` | optional, ≤ 10 host globs (`api.github.com`, `*.example.com`), no IP literals of private ranges unless `WebFetch:AllowPrivateNetworks` |
| `ttlMinutes` | optional, 5 to `MaxTtlMinutes`, default `DefaultTtlMinutes` |
| `replace` | optional, default false |

- It is a sleeping tool (spec 06 §6.2), risk `ReadOnly`, and it is not gated: asking the user is not an action. It's in `BuiltinTools.DefaultSet` and can be turned off in the agent editor, unlike `ask_user`.
- If a valid secret with that name already exists for `(thread, agent)` and `replace` is false, it returns `{ status: "available", name, expiresAt }` immediately without asking.
- Otherwise it creates a `Secret` input request and sleeps on `input.answer` (no timeout; the user can decline).

It returns one of:
- `{ status: "provided", name, expiresAt, use: "<how to use it>" }`
- `{ status: "declined", name }`
- `{ status: "unavailable", reason }` (store full, server restarted before use, …)

The `use` text depends on the agent:
- With a sandbox: "`$GITHUB_TOKEN` is set in your shell commands."
- External CLI: see §6.4.
- With allowed hosts: "Use `{{secret:GITHUB_TOKEN}}` in `web_fetch` headers for api.github.com."

**It never returns the value.**

### 5.2 Endpoints

| Method & path | Notes |
|---|---|
| `POST /api/input-requests/{id}/secret` | `{ value: string, ttlMinutes?: number }` → `204`. Only for kind `Secret`, `Pending`. `400 invalid_secret_value` (empty, > `MaxValueBytes`, control characters other than `\n`, `\r` and `\t`), `400 invalid_ttl`, `409 not_pending`, `409 too_many_secrets`. |
| `POST /api/input-requests/{id}/answer` | for kind `Secret` → `400 use_secret_endpoint`, so the value never passes through the generic answer path |
| `POST /api/input-requests/{id}/cancel` | declines: the tool returns `declined` |
| `GET /api/threads/{threadId}/session-secrets` | `SessionSecretInfo[]` (no values) |
| `DELETE /api/threads/{threadId}/session-secrets/{agentId}/{name}` | forget → `204`; the agent sees it gone at its next step |

All of these need an authenticated user (cookie, device token, embedded), never an agent identity or MCP client (D16). Request and response logging leaves out the body of the `secret` endpoint entirely. Problem details never echo the value.

## 6. Behavior

### 6.1 Names
- Names are environment variable names: `^[A-Z][A-Z0-9_]{0,63}$`.
- Reserved and refused with `invalid_secret_name`:
  - `PATH`, `HOME`, `USER`, `SHELL`, `PWD`, `LANG`, `TERM`, `LD_*`, `DYLD_*`
  - anything starting with `OTOMO_`
  - the variables the external CLIs use for their own auth (`ANTHROPIC_*`, `CLAUDE_*`, `OPENAI_*`, `CODEX_*`), so a session secret can never stand in for D5's model key path
  - names of the template's `EnvVars` / `SecretEnvVars`, so a session secret never silently shadows a template value
  - (An agent's own secret variables, spec 32, aren't refused: `request_secret` reports them `available`, and with `replace` the session secret overrides them in the conversation, spec 32 §6.4.)

### 6.2 Answering
`POST …/secret`:
1. Validates the request and the value.
2. Calls `ISessionSecretStore.Set` (expiry = now + the user's `ttlMinutes`, or the payload's).
3. Performs spec 15 §6.3's single harness commit with the response `{ provided: true, expiresAt }`.

If the commit fails, the value is removed again before the error is returned. A store entry without an answered request would be invisible to the user.

The value is only in the request body, the store, and the places of use in §6.3–§6.5.

### 6.3 Native agents with a sandbox
- `shell` (foreground and `background`) passes `ISessionSecretStore.EnvFor(thread, agent)` as `ExecRequest.Env`. sandboxd sets it for that process and its children only (spec 09). Nothing is written to the container's environment, `/proc/1/environ`, the volume or the sandbox log.
- File tools, terminals the user opens, stdio MCP servers and the browser don't get session secrets.
- The approval card of a `shell` call shows the command as the model wrote it (`$GITHUB_TOKEN`), plus a chip "uses session secret GITHUB_TOKEN" for every referenced name (`$NAME`, `${NAME}`).

### 6.4 External CLI agents
- `request_secret` is offered by otomo's MCP server to agent identities. Like `ask_user` (D85), the server handles it in its own way: it creates the input request in the run's thread (`X-Otomo-Run`) and holds the MCP call until it's answered.
- The CLI's own shell inherits the CLI process's environment, which can't be changed mid-run. So session secrets reach the CLI through files on a **tmpfs**:
  - Sandboxes get a tmpfs mount at `/run/otomo/secrets` (`mode=0700`, owned by `agent`, size 1 MB). It is not on the volume and disappears when the container stops.
  - When a secret is provided, the server writes it to `/run/otomo/secrets/<threadId>/<NAME>` (`0600`) through sandboxd.
  - The tool result's `use` text says: "Read it with `$(cat /run/otomo/secrets/<threadId>/GITHUB_TOKEN)`; from the next turn on it is also `$GITHUB_TOKEN`."
- At every CLI launch (spec 08 §6.1), the thread's secrets become `EnvFiles` of the CLI process (`NAME → /run/otomo/secrets/<threadId>/NAME`). So from the next turn on they are plain environment variables of the CLI and its tools.
- The files are deleted on forget, expiry and thread deletion. After a sandbox resume (the tmpfs is empty again), the server rewrites them from the store. When the server starts, it empties `/run/otomo/secrets` in every running sandbox it reconnects to, because its store is empty after a restart.

### 6.5 Without a sandbox: placeholders
- `web_fetch` gets an optional `headers` object (≤ 20 headers; names are tokens; values ≤ 8 KB). A header value may contain `{{secret:NAME}}`.
- The server substitutes it **after** the approval gate and only when the request's host matches one of the secret's `allowedHosts`. Otherwise the call fails with `secret_host_not_allowed`, and the secret is not sent.
- Redirects to another host drop every header that contained a placeholder.
- The approval key stays the host. The card shows the placeholder, never the value.
- Placeholders anywhere else (URL, body, other tools' arguments) are not substituted in v1. They are left as text and the tool result says so.

### 6.6 Output redaction
Every text that comes back from a place a session secret could reach is passed through `ISecretRedactor` **before** it is memoized, committed, streamed or logged:
- `shell` stdout/stderr and the background log reads
- `read_file`, `search_files`
- `web_fetch` bodies and headers
- MCP tool results
- external CLI events (assistant text, tool calls and tool results in the mapped stream, spec 08)
- sandbox and setup logs
- error messages

What it replaces:
- Matches of the raw value with `[secret:NAME]`.
- For values of at least `MinRedactableLength` characters, also their base64, base64url, URL-encoded and hex forms, and each line of a multi-line value (PEM keys).

The model's own tool arguments are redacted too, in case it echoes a leaked value back.

Values shorter than `MinRedactableLength` are stored and used, but the card warns that they can't be redacted reliably.

The redactor is a known limit, not a guarantee: a command that transforms the value (reverses it, splits it, encrypts it) defeats it. §8 says so.

### 6.7 Context
When the thread has session secrets for the agent, `ContextBuilder` adds a block after the instructions:

```
<session_secrets>
GITHUB_TOKEN — expires 18:00 (Europe/Vienna); $GITHUB_TOKEN in shell commands; web_fetch headers for api.github.com via {{secret:GITHUB_TOKEN}}
</session_secrets>
```

It lists names, expiry and use only. Spec 32 adds the agent's own secret variables to the same block (§6.3 there).

The preamble says:
- the values are hidden on purpose
- never try to print, write to files, commit or send a secret anywhere other than where it's needed
- `[secret:NAME]` in tool output means a value was hidden

### 6.8 Lifetime
- A session secret ends at `ExpiresAt`, on "Forget", on thread deletion, and on server restart.
- Archiving a thread forgets its secrets.
- Cancelling a run doesn't forget them. The user may want to continue.
- A `Pending` secret request is cancelled with its run (spec 15 §6.4).
- After a restart, `request_secret` asks again when the agent needs it.
- An expired secret emits `sessionSecret.expired`, so the chat updates its list. The agent learns it from the context block at its next step.

### 6.9 Notifications
`InputRequested` for a secret request uses the title "{agent} needs a secret" and the body "{NAME} — open the conversation to provide it". The agent's reason isn't in the body, because external channels are third parties. Notifications never have an action that answers. Providing a secret always happens in the app.

## 7. UI

- **Secret card** (chat and inbox):
  - The agent's avatar and the name in monospace.
  - The reason, rendered as markdown under the label "The agent says" (it's untrusted text).
  - The allowed hosts as chips, or "Only for its sandbox commands".
  - A password field with show/hide (`autocomplete="off"`, `spellcheck="false"`, never stored in the composer's draft storage, cleared after submit).
  - "Keep for": 1 h / 8 h / 24 h / the agent's value.
  - Buttons **Provide** and **Decline**.
  - A line of text: "The agent can use this value but won't see it. Anything running in its sandbox can read it while a command runs."
  - Answered cards collapse to "Provided GITHUB_TOKEN · expires 18:00 · Forget" or "Declined GITHUB_TOKEN".
- **Conversation menu → Secrets**: the session secrets of the thread with agent, expiry, hosts and **Forget**. The chat header shows a small key badge while the thread has any.
- **Replacing**: a request with `replaces: true` says "replaces the GITHUB_TOKEN you gave earlier".

## 8. Configuration & security

- **D16:** only authenticated users can provide a secret. Agents, MCP clients and bridge calls can't. A tool result that asks the user to paste a secret into the chat is just text. The preamble tells the agent to use `request_secret` instead of asking in plain chat.
- **Where the value is:** in the request body (TLS), the store (process memory, zeroed on removal), the process environment of the commands that use it, the tmpfs files for external CLIs, and the outgoing request of a substituted `web_fetch` header.
- **Where it isn't:** the database, the harness, thread entries, events, model context, logs, traces, diagnostics bundles, backups and exports. Tests check each of these (§10).
- **Remaining risks** (documented in `docs/security.md`, threat T7):
  - Code running in the sandbox during a command can read the value and send it anywhere the sandbox can reach.
  - A prompt-injected agent can ask for a secret with a plausible reason.

  Mitigations:
  - the card shows the reason as the agent's words, and the hosts
  - `web_fetch` only sends to allowed hosts
  - `shell` stays gated by the approval policy, with the "uses session secret" chip
  - redaction keeps leaked values out of context and storage
  - the egress proxy (spec 09 §11) is the full fix
- **Multi-user:** a secret belongs to `(thread, agent)` and records who gave it. Guest agents in the same thread and delegated child threads don't see it (§11).

## 9. Tasks

| ID | Task | Acceptance |
|---|---|---|
| SS-01 ✅ | This spec, D87, glossary entries, README row, cross-references in specs 06, 08, 09, 15 and `docs/security.md` | Docs merged |
| SS-02 ✅ | `InputRequestKind.Secret`, `SecretPayload` / `SecretResponse`, `ISessionSecretStore` (memory, expiry timer with `TimeProvider`, zeroing, `MaxPerThread`), `sessionSecret.*` events | Unit tests: set/get/replace/forget/expire with a fake time provider; values zeroed after removal; `ToString` and JSON serialization never contain the value |
| SS-03 ✅ | `request_secret` tool (validation, reserved names, `available` short cut, sleeping on `input.answer`), `POST …/secret`, `use_secret_endpoint` on `/answer`, cancel = decline, thread secret list and forget endpoints | Integration tests with `FakeChatClient`: request → provide → tool returns `provided` without the value; decline; `409 not_pending`; invalid names/values; the `input_requests` row, thread entries, harness tables and the event stream contain no value (search the SQLite file for the value bytes) |
| SS-04 ✅ | `ISecretRedactor` (raw, base64, base64url, URL, hex, per line) wired into every tool result, MCP result, external CLI mapping, sandbox logs and error paths before memoization; redaction of tool arguments | Unit tests per encoding; integration test: `shell` `echo $TOKEN` / `echo $TOKEN \| base64` → `[secret:TOKEN]` in the result, thread and context |
| SS-05 ✅ | `shell` env injection from the store; approval card chip for referenced names; `ContextBuilder` `<session_secrets>` block and preamble lines | Tests with `FakeSandboxProvider`: `ExecRequest.Env` has the value only for that agent's thread, not another thread's or a guest's; context golden test |
| SS-06 ✅ | `web_fetch` `headers` with `{{secret:NAME}}` substitution after the gate, `allowedHosts`, redirects drop the header, `secret_host_not_allowed` | Tests against a local HTTP server: header arrives for an allowed host, is refused for others, is dropped on a cross-host redirect; the card shows the placeholder |
| SS-07 ✅ | External CLIs: `request_secret` on otomo's MCP server (held call), tmpfs `/run/otomo/secrets` in the sandbox launch, file writes and deletes, `EnvFiles` at CLI launch, rewrite after resume, cleanup on server start | Tests with the fake sandbox and golden CLI arguments: file written `0600` on provide, removed on forget; the next launch has `EnvFiles` for it; the Docker test checks that the tmpfs is not on the volume |
| SS-08 ✅ | Secret card (chat and inbox), conversation Secrets list with Forget, key badge, notification text; API client regenerated; drafts never store the field | Vitest for the card (submit, decline, show/hide, cleared after submit, short value warning); Playwright with the Fake provider: an agent asks, the user provides, the next `shell` call sees the variable, the chat never shows the value |
| SS-09 ✅ | Docs: `docs/guides/session-secrets.md` (what the agent can and can't see, sandbox caveat, expiry), `docs/security.md` T1/T7, readme feature list | Guide merged |

### 9.1 Implementation notes

- **SS-02:**
  - The store, its options and the value type are in `Otomo.Runtime.SessionSecrets`. `SessionSecretStore` is a singleton, and the server binds `Otomo:SessionSecrets`.
  - Events go on the thread's topic, with a `SessionSecretInfo` as data:
    - `sessionSecret.provided` on set and replace
    - `sessionSecret.forgotten` on remove and thread removal
    - `sessionSecret.expired` when the timer removes a secret
  - One timer, from the `TimeProvider`, fires at the earliest expiry. In between, reads ignore expired secrets. Secrets that have expired don't count toward `MaxPerThread`.
  - `Set` copies the caller's buffer into a pinned array. Replacing, forgetting, expiry and disposing zero that array. `Set` refuses empty or too long values (`400 invalid_secret_value`) and an expiry that isn't in the future (`400 invalid_ttl`).
  - `SessionSecretValue` exposes the value only through `Bytes` and `Reveal()`. Its JSON converter throws on write and on read.
  - `/answer` already refuses `Secret` requests with `400 use_secret_endpoint`, and `InputRequestService.Validate` never accepts a response for them.
- **SS-03:**
  - `IInputRequestService.ProvideSecretAsync` does §6.2: it validates the value, calls `Set` (it zeroes its UTF-8 copy afterwards), and commits the answer. If the commit fails, it removes the secret again. A request of another kind gets `400 not_a_secret_request`.
  - Cancelling a secret request answers `{ provided: false }`, and the tool returns `declined`.
  - `IRuntimeStore.GetSandboxEnvNamesAsync` gives the reserved template names. It uses the template of the agent's sandbox, else the configured one, else the workspace default. Without a sandbox, the list is empty.
  - Allowed hosts:
    - They are lowercased and deduplicated.
    - A `*.` wildcard needs a dot after it (`*.com` is refused).
    - `*.example.com` matches subdomains, not `example.com`.
  - An agent without a sandbox must give `allowedHosts`, because nothing else could use the secret (`invalid_arguments`).
  - `request_secret` returns errors as `invalid_secret_name` and `invalid_arguments`. For `unavailable`, the result also carries the `name`.
  - Archiving and deleting a thread through the API call `RemoveThread`.
  - The home inbox shows "Needs a secret: NAME", not the reason.
  - D16: agent identities reach otomo only through the sandbox bridge (`/mcp`), never `/api`. A bearer token that isn't a user's device or embedded token doesn't authenticate, so the fallback policy answers `401`. A principal without a user ID gets `403 user_required`.
- **SS-04:**
  - `SessionSecretStore` is also the `ISecretRedactor`. It computes a secret's patterns once in `Set` (`SecretRedaction.PatternsOf`), longest first, and replaces them in this order:
    - The raw value, from `SecretRedaction.MinRawLength` (4) characters. Shorter values aren't replaced, because they would garble ordinary output.
    - From `MinRedactableLength` characters, also:
      - the JSON-escaped forms (default and relaxed encoder)
      - base64 with and without padding, and base64url
      - the part of the base64 text that doesn't depend on its neighbours, for the three alignments, so `echo $TOKEN | base64` and `user:token` basic auth are found too
      - `Uri.EscapeDataString` and form URL encoding
      - upper- and lowercase hex
      - each line of a multi-line value
  - `Redact(threadId, …)` uses the secrets of the thread's agents. `RedactAll` uses every secret of the process; it is for logs. An expired secret is still replaced until the timer removes it.
  - JSON is walked string by string, property names included, because the serializer escapes characters such as `+` differently than the patterns do.
  - Where it's applied:
    - Every tool result goes through `ToolTaskDefinition.Finish` before it is committed. That covers shell, file, `web_fetch`, MCP and error results, and the exception message in `tool_failed`. Progress notes are redacted too.
    - Tool call arguments are redacted when the step commits them, so the entry, the model's context and the tool all see `[secret:NAME]`.
    - Results of the otomo MCP server (`McpRuntimeTools`).
    - External CLI events and their stderr tail.
    - Logs:
      - `SessionSecretEnricher` redacts every string property, also inside objects.
      - `SessionSecretSink` wraps the console, file and database sinks and redacts the message template and the exception text. A `LogEvent` keeps those read-only, so the sink passes on a copy, with a `RedactedException` that shows only the redacted text.
      - Logs forwarded to OpenTelemetry providers get the enricher only.
  - `IToolHost.MemoAsync` isn't wrapped. Shell, file, `web_fetch` and MCP results aren't memoized. The memos that do exist (`publish_artifact`, knowledge, screenshots, delegation) hold files and IDs that redaction would corrupt.
  - The store takes no `ILogger`, because the logger factory needs the redactor. It resolves a logger from a scope only when publishing an event fails.
  - The `shell` `echo $TOKEN` test comes with SS-05, which injects the env. The SS-04 integration test uses a test tool that prints the value plainly, as `echo … | base64` output and inside JSON.
- **SS-05:**
  - `shell` passes `EnvFor(thread, agent)` as `ExecRequest.Env`, and for `background` as `ProcessStartSpec.Env`. It passes nothing when there are none. sandboxd's `meta.json` keeps only the command.
  - `exec_in_agent_sandbox` passes no secrets, because they belong to the calling agent's own thread and sandbox.
  - A background process keeps the environment it started with after its secret ends. Forgetting a secret doesn't reach a process that is already running.
  - `ApprovalPayload.SessionSecrets` lists the names a `shell` command references (`$NAME`, `${NAME}`) that the thread has for the agent. A referenced name the thread doesn't have isn't shown. The card shows a chip "uses session secret NAME" under the command.
  - `RunContextLoader` reads `List(thread, agent)` into `RunContext.SessionSecrets`. `ContextBuilder` adds a "Session secrets" section after the instructions, with the `<session_secrets>` block, one line per secret ordered by name:
    - the expiry in the workspace's time zone (`HH:mm`, with the date when it isn't today) and the zone's ID
    - `$NAME in shell commands` only when the run has a sandbox
    - the `web_fetch` header use only when the secret has allowed hosts (SS-06 makes the placeholder work)
  - The preamble lines are always there, so the stable prefix doesn't change when a secret is provided. Only the section after the instructions does.
- **SS-06:**
  - `web_fetch` takes `headers`: at most 20, names that are HTTP tokens, values of at most 8,192 characters with no control characters other than tab (`invalid_header`).
  - The HTTP stack's own headers are refused, so they can't be used to smuggle requests: `Host`, `Content-Length`, `Transfer-Encoding`, `Connection`, `Upgrade`, `Keep-Alive`, `TE`, `Trailer`, `Expect`, `Proxy-*`.
  - Placeholders are `{{secret:NAME}}`. They are filled in when the tool runs, which is after the approval gate. The secret must be the calling agent's own in this thread; otherwise the call fails with `secret_not_available`, which points to `request_secret`.
  - A host the secret isn't allowed for gets `secret_host_not_allowed`, and nothing is sent. The same goes for a secret without allowed hosts.
  - A value with line breaks can't go into a header (`secret_not_usable_in_header`).
  - With headers, `PublicHttpFetcher` follows redirects itself, with the same SSRF check on every connection. A header that had a placeholder is sent only while the URL stays on the first URL's origin (scheme, host and port). Other headers are kept.
  - A placeholder in the URL is fetched as written, and the result starts with a note saying placeholders are filled in only in headers.
  - The approval card shows the arguments with the placeholder. The approval key stays the host.
  - A response that echoes the value is redacted by SS-04 like any tool output.
- **SS-07:**
  - otomo's MCP server offers `request_secret` to agent identities, with the native tool's schema and checks (`RequestSecretTool.PlanAsync`).
    - It needs one of the agent's runs (`X-Otomo-Run`, else `run_required`). It creates the `Secret` request (source `bridge`) in that run's thread and holds the call through `InProcessInputs`, like `ask_user`.
    - It returns `provided`, `available`, `declined` or `unavailable` with the name, the expiry and the use text, never the value.
  - Sandboxes get a Docker tmpfs at `SandboxdApi.SessionSecretsPath` (`/run/otomo/secrets`): `rw,nosuid,nodev,noexec,size=1m,mode=0700,uid=1000,gid=1000`.
  - `SessionSecretFiles` writes `<threadId>/<NAME>` with `0600` through sandboxd. It writes nothing when the tmpfs isn't mounted (a container created before this change), because the files would then stay in the container's writable layer. The use text then asks for a sandbox restart.
  - At every external CLI launch, the thread's secrets for the agent are written again, which also covers a resumed sandbox, and become `EnvFiles` next to the CLI account's.
  - `ISessionSecretStore.Changed` reports provided, forgotten and expired secrets. `SessionSecretFileCleaner` deletes the file of a forgotten or expired secret, or of a deleted thread, in the agent's sandbox when it's live. It never starts a sandbox, because a stopped one has an empty tmpfs.
  - When the server connects to a container that was already running (`Started == false`, e.g. after a server restart), it empties the tmpfs once per sandbox and process.
- **SS-08:**
  - `InputRequestCard` hands `Secret` requests to `SecretRequestCard`. That card is the same in the chat and the inbox. The value is only in the card's own field: it isn't part of the composer draft, and it's cleared after sending.
  - Under 8 characters (`minRedactableLength`), the card warns that redaction can't hide the value.
  - "Keep for" offers 1 h, 8 h and 24 h, plus the agent's value when that's different. The agent's value is preselected.
  - "Forget" on an answered card appears only in the chat, which knows the thread and agent. The inbox shows the summary line only.
  - The thread header (`ThreadActions`) loads `GET /api/threads/{id}/session-secrets` and refreshes it on `sessionSecret.provided`, `.forgotten` and `.expired`. It shows the key badge with the count, and the conversation menu has **Secrets**, which opens `SessionSecretsDialog`.
  - The `InputRequested` notification for a secret says "{agent} needs a secret" with the body "{NAME} — open the conversation to provide it". It never includes the reason.
  - No endpoint changed, so the API client is the same.
  - The e2e test uses the fake sandbox's `printenv NAME`, which prints the command's own variable. The test checks that the shell got the value and that the thread's entries have only `[secret:NAME]`.
- **SS-09:**
  - The user guide is `docs/guides/session-secrets.md`. `docs/security.md` covers session secrets in T1 and T7 and in its own section with the residual risks.
  - The readme lists the feature and links the guide.

## 10. Tests

- **No-leak test (required for SS-03 to SS-07):** a scripted run provides a random 40-character value, uses it in `shell`, echoes it plainly and encoded, and fetches with it. Afterwards the test searches the database files, the harness storage, the log sink, the trace exporter, a diagnostics bundle, a backup archive and a workspace export for the value and its encodings, and finds none.
- Restart test: provide, restart the server, and check that the store is empty, the context block is gone, the CLI files are removed, and `request_secret` asks again.
- D16 test: an agent identity and an MCP client calling `POST …/secret` get `403`.

## 11. Open questions / later

- "Also save to Settings → Secrets" on the card: turn a session secret into a permanent workspace `Secret` attached to the agent. Specified as **Keep for this agent** in spec 32 §6.7, with agent secret variables as the place.
- Passing a session secret to a delegated child or a guest agent, with the user's consent per request.
- Placeholders in MCP tool arguments and `web_fetch` bodies.
- The egress proxy (spec 09 §11), so sandbox commands get placeholders and the proxy adds the real value for allowed hosts only. That would let sandbox use follow `allowedHosts` too.
- Optional "only while I'm here" lifetime: forget when the user's last client leaves the thread.
