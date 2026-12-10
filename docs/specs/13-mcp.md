# 13 — MCP (Model Context Protocol)

## 1. Goal & scope

Let agents use tools from MCP servers, and let MCP clients (other AI apps, external CLIs in sandboxes) use otomo through its own MCP server.

**In scope:** the MCP server registry, stdio servers running in sandboxes and HTTP servers called from the server, OAuth for remote servers, tool discovery and mapping (names, risk, replay), the per-agent allowlist, session pooling, elicitation → input requests, the otomo MCP server at `/mcp` with identity-based tool sets, endpoints and UI.

**Out of scope:** the content of workspace-control tools (17), artifact publishing semantics (14), approval rules (15).

## 2. Depends on

- 02 (`McpServer`, `Secret`), 05 (`McpBinding`), 06 (tool registry), 09 (`/v1/stdio`, host bridge), 15 (approval gate, input requests).

## 3. Concepts

- **MCP server definition** (`McpServer`): how to reach a server and its cached tool list.
- **Binding** (`McpBinding`): an agent uses a server, optionally only some of its tools.
- **otomo MCP server**: otomo's own MCP endpoint. Its tools depend on who calls: an **agent identity** (via the sandbox host bridge) or a **user identity** (device token or cookie, e.g. the user's Claude Desktop managing otomo).

## 4. Data model

`McpServer` from spec 02. OAuth tokens are `Secret`s of kind `OAuthToken` (JSON with access token, refresh token, expiry), referenced by `OAuthTokenSecretId`.

## 5. Contracts

Built on the official `ModelContextProtocol` C# SDK (D12): `McpClient` for outgoing connections, `ModelContextProtocol.AspNetCore` for `/mcp`.

```csharp
public interface IMcpClientPool
{
    /// Returns a connected client for (agent, server); creates it if needed. Stdio servers start inside the agent's sandbox.
    Task<McpClientLease> AcquireAsync(Guid agentId, Guid mcpServerId, CancellationToken ct);
    Task<IReadOnlyList<McpToolInfo>> DiscoverToolsAsync(Guid mcpServerId, Guid? agentIdForStdio, CancellationToken ct);
}

public sealed class McpToolProvider : IToolProvider   // spec 06 §5.3
{
    // For each binding: cached tools (filtered by AllowedTools) → McpAgentTool
}
```

### 5.1 Transports
- **Stdio** (`Transport = Stdio`): the pool opens sandboxd `GET /v1/stdio` (spec 09 §5.2) with `Command`, `Args`, `Env` and the decrypted `SecretEnv` (passed only to this process), and wraps the WebSocket as the SDK's stream transport. Requires the agent to have a sandbox (validation in spec 05). Typical: `npx -y @modelcontextprotocol/server-github`, `uvx mcp-server-fetch`.
- **HTTP** (`Transport = Http`): the SDK's HTTP client transport (streamable HTTP, with SSE fallback) to `Url`, with `Headers` and decrypted `SecretHeaders`; `Auth = Bearer` adds `Authorization: Bearer <secret>`; `Auth = OAuth` uses §6.3.

### 5.2 Tool mapping
- Name: `mcp__<server.Name>__<tool.name>`; if longer than 64 characters, truncate and append `_<6-char hash>`. Names are sanitized to `[a-zA-Z0-9_-]`.
- Description: the tool's description prefixed with `[<server name>]`.
- Input schema: as given (must be a JSON object schema; otherwise the tool is skipped with a warning in the server's status).
- Risk and replay from MCP tool annotations: `readOnlyHint` → `ReadOnly`/`Safe`; `destructiveHint` → `Destructive`/`Interrupted`; `idempotentHint` → `Replay = Safe`; `openWorldHint` → `External`; no annotations → `Write`/`Interrupted`. `McpServer.DefaultApproval` and per-tool overrides in the agent config adjust approval (spec 15).
- Results: text → text content; image → stored `FileObject` + image content; embedded resource → text (truncated) with its URI; `structuredContent` → JSON content; `isError: true` → `ToolResultStatus.Error`.

### 5.3 Endpoints

| Method & path | Notes |
|---|---|
| `GET/POST /api/mcp-servers`, `GET/PUT/DELETE /api/mcp-servers/{id}` | CRUD; secrets set through write-only fields; delete → 409 if bound |
| `POST /api/mcp-servers/{id}/test` | `{ agentId? }` (needed for stdio: whose sandbox) → `{ ok, serverInfo, tools: McpToolInfo[], error? }`; updates `ToolCache` |
| `GET /api/mcp-servers/{id}/tools` | cached tools with mapped risk |
| `POST /api/mcp-servers/{id}/oauth/start` | `{ }` → `{ authorizationUrl }` |
| `GET /api/mcp-servers/oauth/callback` | `?code=&state=` — completes OAuth, redirects to the UI |
| `DELETE /api/mcp-servers/{id}/oauth` | forget tokens |
| `POST /api/mcp-servers/import` | `{ json }` — accepts the common `mcpServers` JSON shape used by desktop AI apps and creates definitions |

## 6. Behavior

### 6.1 Discovery
On create/update and on "Test", connect and `ListTools`; store `ToolCache` and `ToolCacheUpdatedAt`. Servers that announce `tools/list_changed` refresh the cache when notified. Agents always see the cached list (fast context building); calling a tool that disappeared returns `tool_not_available`.

### 6.2 Sessions
Pool key: `(agentId, serverId)` for stdio (per sandbox), `serverId` for HTTP servers without per-agent state. Sessions close after 10 minutes idle and when the sandbox stops. A failed connection is retried once per tool call; persistent failure returns `mcp_unavailable` to the model.

### 6.3 OAuth (remote servers)
Use the SDK's client OAuth support (authorization code + PKCE, dynamic client registration when the server supports it). Redirect URI: `<PublicBaseUrl or request origin>/api/mcp-servers/oauth/callback`; `state` binds to the user and server and expires in 10 minutes. Tokens are stored in the server's OAuth secret and refreshed automatically; refresh failure marks the server `needs_reauth` (shown in UI, tool calls return `mcp_auth_required`).

### 6.4 Elicitation and sampling
- **Elicitation** requests from a server during a tool call create an `InputRequest(Question)` (spec 15) with the server's message and requested schema, and block the call until answered (timeout 30 minutes → decline). The tool task stays in `execute`; after a server restart the call is `Interrupted` (MCP sessions do not survive restarts).
- **Sampling** requests are declined in v1.

### 6.5 otomo MCP server (`/mcp`)
Mapped with `MapMcp("/mcp")` from `ModelContextProtocol.AspNetCore`, stateful sessions. The caller's identity selects the tool set:

| Identity | How | Tools |
|---|---|---|
| **Agent** (via host bridge) | bridge requests carry the agent and sandbox; optionally bound to an external run (`X-Otomo-Run`) | The agent's own otomo tools: `publish_artifact`, `ask_user`, `knowledge_search` (its KBs), `get_agent_status`, `delegate_to_agent` (if enabled), `permission_prompt` (only during an external-CLI run, spec 08 §6.4), workspace-control tools (if enabled, spec 17) |
| **User** (device token / cookie) | normal auth | `list_agents`, `get_agent`, `send_message` (submit to an agent, returns thread/run IDs), `get_thread_entries`, `list_input_requests`, `answer_input_request`, `list_artifacts`, `get_artifact`, plus workspace-control tools (spec 17), all gated by approval in otomo's UI only when called by an agent — the user's own calls are trusted |

Agent-identity calls go through the same approval gate as native tool calls (spec 15) using the agent's policy.

## 7. UI

- **Settings → MCP servers**: list with status (connected, error, needs re-auth), tool count; add dialog with transport tabs (Stdio: command, args, env, secret env; HTTP: URL, headers, secret headers, auth type), "Import JSON", "Test" (shows tools and annotations), "Connect" button for OAuth.
- Agent editor → MCP section: bind servers, per-tool checkboxes, per-tool approval override.
- Settings → "Use otomo from other apps": shows the `/mcp` URL and how to create a device token for an MCP client.

## 8. Configuration & security

- Stdio servers only run in sandboxes (D12); the host never executes MCP server commands.
- Secret env vars and headers are decrypted only when opening the connection; they are not stored in the sandbox's global environment.
- MCP tool output is untrusted (D16). MCP tool descriptions are also untrusted text in the prompt; the UI shows them on the Test screen so the user can review.
- The otomo MCP server never exposes user-identity tools to agent identities.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| MC-01 | `McpServer` CRUD endpoints with write-only secret fields, JSON import | Integration tests |
| MC-02 | Stdio transport over sandboxd `/v1/stdio` WebSocket | Test with a fixture MCP server script in the `full` image (Docker category) |
| MC-03 | HTTP transport with headers/bearer | Test against an in-process MCP server built with the SDK |
| MC-04 | Tool discovery, cache, name/risk/replay mapping | Unit tests for mapping rules incl. long names |
| MC-05 | `IMcpClientPool` sessions, idle close, retry; `McpToolProvider` + `McpAgentTool` result mapping | Tool call round trip through the runtime with a fake MCP server |
| MC-06 | OAuth flow (start, callback, refresh, needs-reauth) | Test with a local OAuth-protected MCP fixture server |
| MC-07 | otomo MCP server `/mcp` with agent and user identities and their tool sets; approval gate for agent identity | Test: bridge-identity client sees only agent tools; user client sees user tools |
| MC-08 | Elicitation → `InputRequest` round trip | Test with a fixture server that elicits |
| MC-09 | UI: server list, editor, test results, OAuth connect, agent bindings | Playwright with an in-process HTTP MCP fixture |

## 10. Tests

- `Otomo.TestKit.McpFixtures`: an in-process MCP server (HTTP) with tools covering every annotation combination, an elicitation tool and an image-returning tool; a stdio variant as a small Node script for Docker tests.

## 11. Open questions / later

- MCP prompts as slash commands; MCP resources browser.
- Sampling support routed to the agent's model with approval.
- A curated catalog of popular MCP servers with one-click setup.
