# 09 — Sandboxes

## 1. Goal & scope

Give each agent its own isolated computer: a container with a persistent home volume, reachable by the server through the in-container daemon **sandboxd**. Sandboxes are built from reusable **templates** (base image, Dockerfile fragment, setup scripts, env vars, secrets, repos), suspend when idle, and survive rebuilds (D6, D10).

**In scope:** `ISandboxProvider` and the Docker provider, container and network layout, sandbox images, sandboxd (exec, processes, files, PTY terminals, ports, host bridge), templates and image builds, provisioning and reconciliation, idle suspend, the terminal WebSocket, port preview, sandbox and template endpoints and UI.

**Out of scope:** browser and screen streaming inside the sandbox (10, which adds sandboxd endpoints); egress filtering and secret-placeholder proxy (later, §11).

## 2. Depends on

- 02 (`Sandbox`, `SandboxTemplate`, `Secret`), 03, 05 (`SandboxSettings`), 07 (provisioning runs inside durable phases).

## 3. Concepts

Sandbox, sandbox template, sandbox provider, sandboxd, terminal (glossary).

```
Host
 ├─ otomo-server ── HTTP 127.0.0.1:<hostPort> + token ──┐
 │                                                       ▼
 └─ Docker ── container otomo-sbx-<id>  (user agent, uid 1000)
               ├─ tini → sandboxd :7000           (exec, files, processes, pty, ports, bridge)
               ├─ volume otomo-sbx-<id> → /home/agent
               │     ├─ workspace/                 (the agent's working folder)
               │     ├─ .otomo/proc/<processId>/    (stdout, stderr, meta.json)
               │     ├─ .otomo/skills/<name>/        (synced skills, spec 12)
               │     └─ .local/, dotfiles, CLI logins (spec 08)
               └─ 127.0.0.1:7001 host bridge (in-container → otomo, §5.4)
```

## 4. Data model

`Sandbox`, `SandboxTemplate` from spec 02. The sandboxd token lives in `DataDir/sandboxes/<sandboxId>/token` (0600) and is copied into the container at `/run/otomo/token` (0400, owner `agent`) before first start.

## 5. Contracts

### 5.1 Provider

```csharp
public interface ISandboxProvider
{
    SandboxProviderKind Kind { get; }
    Task<EngineStatus> GetEngineStatusAsync(CancellationToken ct);                      // available? version? socket
    Task<SandboxRuntimeInfo> EnsureRunningAsync(Sandbox sandbox, SandboxTemplate template, IProgress<SandboxProgress>? progress, CancellationToken ct);
    Task StopAsync(Sandbox sandbox, CancellationToken ct);                               // container stopped, kept
    Task RemoveContainerAsync(Sandbox sandbox, CancellationToken ct);                    // volume kept
    Task DeleteAsync(Sandbox sandbox, CancellationToken ct);                             // container + volume + token
    Task<ImageBuildResult> BuildTemplateImageAsync(SandboxTemplate template, IProgress<string> log, CancellationToken ct);
    Task<IReadOnlyList<ObservedContainer>> ListManagedAsync(CancellationToken ct);       // for reconciliation
}

public interface ISandboxManager           // used by the rest of otomo
{
    Task<ISandboxSession> GetSessionAsync(Guid agentId, CancellationToken ct);  // ensures running (idempotent, per-sandbox lock)
    Task<SandboxStatus> GetStatusAsync(Guid sandboxId, CancellationToken ct);
    void Touch(Guid sandboxId);                                                // updates LastActiveAt (debounced)
}

public interface ISandboxSession           // a typed sandboxd client bound to one running sandbox
{
    Guid SandboxId { get; }
    Task<ExecResult> ExecAsync(ExecRequest request, CancellationToken ct);
    Task<ProcessInfo> StartProcessAsync(ProcessStartSpec spec, CancellationToken ct);
    Task<ProcessInfo> GetProcessAsync(string processId, CancellationToken ct);
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReadProcessOutputAsync(string processId, ProcessStream stream, long offset, bool follow, CancellationToken ct);
    Task SignalProcessAsync(string processId, string signal, CancellationToken ct);
    Task<FileStat> StatAsync(string path, CancellationToken ct);
    Task<IReadOnlyList<FileStat>> ListAsync(string path, int depth, string? glob, CancellationToken ct);
    Task<FileContent> ReadFileAsync(string path, long offset, long? limit, CancellationToken ct);
    Task WriteFileAsync(string path, Stream content, string? mode, CancellationToken ct);
    Task<EditResult> EditFileAsync(string path, string oldText, string newText, bool replaceAll, CancellationToken ct);
    Task<SearchResult> SearchAsync(SearchRequest request, CancellationToken ct);
    Task<Stream> DownloadArchiveAsync(string path, CancellationToken ct);                 // tar
    Task UploadArchiveAsync(string path, Stream tar, CancellationToken ct);
    Task<IReadOnlyList<ListeningPort>> ListPortsAsync(CancellationToken ct);
}
```

`FakeSandboxProvider` + `FakeSandboxSession` (in `Otomo.TestKit`) implement these in memory (a virtual file system, scripted exec results).

### 5.2 sandboxd HTTP API (version `v1`)

All requests need `Authorization: Bearer <token>`. JSON uses the source-generated contexts in `SandboxdContracts.cs`. Paths are absolute or relative to `/home/agent/workspace`; sandboxd never restricts paths (the container is the boundary).

| Method & path | Request | Response |
|---|---|---|
| `GET /v1/health` | | `{ version, uptimeSeconds, capabilities: ["browser", "office", ...] }` |
| `POST /v1/exec` | `{ command, cwd?, env?, timeoutSeconds (default 120, max 3600), stdin?, maxOutputBytes (default 1 MB) }` | `{ exitCode, stdout, stderr, durationMs, timedOut, truncated }` — runs `bash -lc <command>` as `agent` |
| `POST /v1/processes` | `{ command, args?, shell?: bool, cwd?, env?, stdin?: string, name? }` | `{ processId, pid }` — detached; stdout/stderr to `~/.otomo/proc/<id>/` |
| `GET /v1/processes` | | list `{ processId, name, pid, status, exitCode?, startedAt, endedAt? }` |
| `GET /v1/processes/{id}` | | same object |
| `GET /v1/processes/{id}/output` | `?stream=stdout\|stderr&offset=0&follow=false` | `application/octet-stream`; with `follow=true` stays open and streams until the process exits |
| `POST /v1/processes/{id}/stdin` | raw bytes | `204` |
| `POST /v1/processes/{id}/signal` | `{ signal: "SIGINT" \| "SIGTERM" \| "SIGKILL" }` | `204` |
| `GET /v1/stdio` (WebSocket) | `?command=&args=&cwd=` + env in the first text frame | starts a process and bridges its stdin/stdout as binary frames (stderr goes to the process log); the process is killed when the socket closes — used for stdio MCP servers (spec 13) |
| `GET /v1/files/stat` | `?path=` | `{ path, type: file\|dir\|symlink, size, mode, modifiedAt }` |
| `GET /v1/files/list` | `?path=&depth=1&glob=` | `FileStat[]` (max 5,000 entries, `truncated` flag) |
| `GET /v1/files/content` | `?path=&offset=&limit=` | bytes; `X-Total-Size` header |
| `PUT /v1/files/content` | `?path=&mode=` + body | `204`; creates parent directories |
| `POST /v1/files/edit` | `{ path, oldText, newText, replaceAll }` | `{ replacements }`; `409 not_found` / `409 ambiguous` |
| `DELETE /v1/files` | `?path=&recursive=` | `204` |
| `POST /v1/files/search` | `{ pattern, path?, glob?, maxResults (default 200), caseSensitive? }` | `{ matches: [{ path, line, text }], truncated }` (ripgrep) |
| `GET /v1/files/archive` | `?path=` | `application/x-tar` |
| `PUT /v1/files/archive` | `?path=` + tar body | `204` (extracts, rejects entries escaping `path`) |
| `GET /v1/ports` | | `[{ port, process? }]` listening TCP ports (from `/proc/net/tcp*`) |
| `ANY /v1/proxy/{port}/{**path}` | | reverse proxy to `127.0.0.1:{port}` inside the container (HTTP + WebSocket) |
| `GET /v1/pty/{session}` (WebSocket) | `?cols=&rows=&command=` | terminal stream (§5.3) |
| `GET /v1/pty` | | `[{ session, command, createdAt, attached }]` |
| `DELETE /v1/pty/{session}` | | `204` (kills the session) |
| `GET /v1/bridge` (WebSocket) | | host bridge (§5.4); opened by the server |

Spec 10 adds `/v1/browser/*` and `/v1/screen`.

### 5.3 Terminals (PTY)

- Terminal sessions are **tmux** sessions (`tmux` is in every sandbox image), so they survive disconnects, keep scrollback, and can be reattached from several clients.
- sandboxd connects each WebSocket to its session with tmux **control mode** (`tmux -C attach -t <session>` over plain pipes): `%output` notifications are unescaped and sent as binary frames; client binary frames are sent with `send-keys -H` (hex); resize uses `refresh-client -C <cols>x<rows>`. This needs no native PTY code in sandboxd (keeps it Native-AOT friendly).
- WebSocket protocol to the client: binary frames = terminal bytes both ways; text frames = JSON control: `{ "type": "resize", "cols": 120, "rows": 32 }`, server → client `{ "type": "exit", "code": 0 }`.
- `command` defaults to `bash -l`. Session names: `[a-z0-9-]{1,32}`; `main` is the default.
- Fallback if control mode proves unreliable during implementation: a tiny static PTY helper binary built in the image (`forkpty` + relay). Record the choice in `docs/decisions.md`.

The server exposes `GET /ws/sandboxes/{sandboxId}/terminal?session=main&cols=&rows=` (spec 03 §5.8), ensures the sandbox is running, and relays frames to sandboxd. Terminal activity counts as sandbox activity (no idle suspend while a terminal is attached).

### 5.4 Host bridge (sandbox → otomo)

Processes in the sandbox sometimes need to call otomo: an external CLI calling the otomo MCP server (spec 08), the `otomo` helper command publishing an artifact. The server usually binds to loopback only, so the sandbox cannot reach it directly. The bridge reverses the direction:

1. When a sandbox starts, the server opens `GET /v1/bridge` (WebSocket) to sandboxd and keeps it open (reconnects with backoff).
2. sandboxd listens on `127.0.0.1:7001` inside the container. Each incoming HTTP request is sent over the WebSocket as frames: a JSON header frame `{ id, method, path, headers }`, body frames `{ id }` + bytes, an end frame. Responses come back the same way (streaming supported, for MCP streamable HTTP).
3. The server dispatches bridge requests into its own pipeline **only** for allowed prefixes: `/mcp` (otomo MCP server, spec 13) and `/bridge/v1/*`. The request is authenticated as "agent <agentId> via sandbox <sandboxId>" — never as the user — so it can only use tools that agent may use.
4. Environment in the sandbox: `OTOMO_BRIDGE_URL=http://127.0.0.1:7001`. The image ships an `otomo` helper script: `otomo publish <path> [--title ...]`, `otomo ask "<question>"` (thin wrappers over `/bridge/v1/*`).

### 5.5 Images

`sandbox/images/base/Dockerfile` and `sandbox/images/full/Dockerfile` are built and published by CI (spec 22) as `ghcr.io/<owner>/otomo-sandbox-base:<version>` and `ghcr.io/<owner>/otomo-sandbox-full:<version>`. `full` takes its parent image as a build argument (`BASE_IMAGE`), so `dev.sh` can build both locally as `otomo-sandbox-base:dev` and `otomo-sandbox-full:dev`.

| Image | Contents |
|---|---|
| `base` | Debian stable slim; `tini`; user `agent` (uid 1000, home `/home/agent`, passwordless `sudo`); bash, git, curl, wget, ca-certificates, openssh-client, ripgrep, fd-find, jq, tmux, zip/unzip, build-essential, Python 3 + pip + venv + `uv`, Node.js LTS + npm; Python libs `python-docx`, `openpyxl`, `python-pptx`, `reportlab`, `matplotlib`, `pandas`; `sandboxd` at `/opt/otomo/sandboxd`; the `otomo` helper; label `io.otomo.capabilities=shell,office-gen` |
| `full` | `base` + Chromium + Playwright (Node) and its dependencies, Xvfb, a minimal window manager, the screen streamer (spec 10), LibreOffice (headless, for PDF previews), fonts (Noto, incl. CJK and emoji); label `io.otomo.capabilities=shell,office-gen,office-convert,browser,desktop` |

`ENTRYPOINT ["/usr/bin/tini", "--", "/opt/otomo/sandboxd"]`, `USER agent`, `WORKDIR /home/agent/workspace`. sandboxd is published as a Native AOT linux-x64 and linux-arm64 binary and copied into the images (multi-arch builds).

The built-in template `default` uses `full`; users can create slimmer templates from `base`.

### 5.6 Endpoints (server)

| Method & path | Notes |
|---|---|
| `GET /api/sandbox/engine` | `{ provider, status: available\|disabled\|unavailable, version?, endpoint?, error? }` |
| `GET /api/sandboxes` | list: `id, agentId, agentName, status, templateId, templateName, updateAvailable, resources, lastActiveAt, volumeSizeBytes?` |
| `GET /api/sandboxes/{id}` | detail incl. capabilities, host port (debug), last error |
| `POST /api/sandboxes/{id}/start` · `/stop` · `/restart` · `/rebuild` | `202`; progress via `sandbox.status` events |
| `DELETE /api/sandboxes/{id}/data` | deletes container and volume (agent keeps `Sandbox.Enabled`; next use re-provisions fresh) |
| `GET /api/sandboxes/{id}/files` | `?path=` list (for the file browser) |
| `GET /api/sandboxes/{id}/files/content` | `?path=&download=` |
| `PUT /api/sandboxes/{id}/files/content` | `?path=` upload |
| `GET /api/sandboxes/{id}/terminals` · `DELETE .../terminals/{session}` | |
| `GET /api/sandboxes/{id}/ports` | listening ports |
| `ANY /api/sandboxes/{id}/ports/{port}/{**path}` | preview proxy (§6.7) |
| `GET /api/sandboxes/{id}/logs` | provisioning, build, setup logs (from `LogEvent` with `SandboxId`) |
| `POST /api/sandboxes/{id}/export` | streams a tar of `/home/agent` (spec 20 §6.4); the UI warns that it may contain CLI credentials |
| `GET/POST /api/sandbox-templates`, `GET/PUT/DELETE /api/sandbox-templates/{id}` | CRUD; built-ins read-only; `POST .../{id}/copy` |
| `POST /api/sandbox-templates/{id}/build` | prebuild the image, `202` |

## 6. Behavior

### 6.1 Engine detection
`DockerSandboxProvider` connects to `Otomo:Sandbox:DockerEndpoint` if set, else tries in order: `DOCKER_HOST`; `unix:///var/run/docker.sock`; `~/.docker/run/docker.sock`; `~/.orbstack/run/docker.sock`; `$XDG_RUNTIME_DIR/podman/podman.sock`; `npipe://./pipe/docker_engine` (Windows). Status is cached and rechecked every 60 s while unavailable. `/api/meta` reports `features.sandbox`.

### 6.2 Template images
`TemplateRevision` = SHA-256 of the template's canonical JSON (spec 02). Image tag: `otomo-tpl-<templateId:N8>:<revision:12>`. Build context (tar, generated in memory):

```dockerfile
FROM <BaseImage>
USER root
<DockerfileFragment>
USER agent
LABEL io.otomo.template-id=<id> io.otomo.template-revision=<revision>
```

Built with the Docker Engine build API; logs streamed to `LogEvent`s (category `Sandbox.Build`) and to the UI. Templates with an empty fragment skip the build and use `BaseImage` directly. Old template images are pruned when no sandbox uses them for 7 days.

### 6.3 `EnsureRunningAsync` (idempotent, per-sandbox async lock)
1. Status `Running` and `/v1/health` answers → return.
2. Ensure the image for the template's current revision exists (build if needed) — progress `building`.
3. Ensure the volume `otomo-sbx-<id>` exists.
4. If no container (or it was built from another revision and the user requested rebuild) → create it:
   - name `otomo-sbx-<id:N12>`, hostname = agent slug, user `agent`;
   - labels `io.otomo.managed=true`, `io.otomo.sandbox-id`, `io.otomo.workspace-id`, `io.otomo.template-revision`;
   - mount volume → `/home/agent`; `ShmSize` 1 GB;
   - port `7000/tcp` → `127.0.0.1:0` (HostPort mode) or none (ContainerNetwork mode, §6.4);
   - limits: `NanoCpus`, `Memory`, `PidsLimit` from `Sandbox.Resources`;
   - `CapDrop: ALL`, `CapAdd: CHOWN, DAC_OVERRIDE, FOWNER, SETUID, SETGID, KILL, NET_BIND_SERVICE, AUDIT_WRITE`; default seccomp; no `--privileged`, no Docker socket;
   - env: template `EnvVars`, resolved `SecretEnvVars` (decrypted at create time, v1 limitation — §8), `OTOMO_BRIDGE_URL`, `OTOMO_AGENT_ID`, `OTOMO_SANDBOX_ID`;
   - copy the token to `/run/otomo/token` with the archive API before start.
5. Start; read the published host port; poll `/v1/health` (timeout 60 s).
6. **First-time setup per revision**: if `~/.otomo/setup-<revision>.done` is missing: clone template repos (credentials from the repo's `SecretId` via a one-shot `GIT_ASKPASS` helper), run `SetupScript` as `agent` with output to the sandbox log; on success write the marker. Setup scripts must be idempotent (they rerun when the revision changes; documented in the template editor).
7. Run `StartupScript` (every start), open the host bridge, sync skills (spec 12).
8. Set `Status = Running`, `LastActiveAt = now`, emit `sandbox.status`.
Failures set `Status = Failed` with `LastErrorCode` (`image_build_failed`, `container_start_failed`, `health_timeout`, `setup_failed`) and throw `OtomoException("sandbox_unavailable")` to the caller.

### 6.4 Networking
- **HostPort mode** (server runs directly on the host, default): all sandboxes join the network `otomo-sandboxes` (bridge, `enable_icc=false` so sandboxes cannot reach each other). The server calls `http://127.0.0.1:<HostPort>`.
- **ContainerNetwork mode** (server itself runs in a container, detected via `/.dockerenv` or `Otomo:Sandbox:ConnectVia=ContainerNetwork`): each sandbox gets its own network `otomo-sbx-<id>-net`; the server's container is connected to each one; the server calls `http://otomo-sbx-<id>:7000`. No host ports are published.
- Outbound internet is allowed by default (agents need it). Egress policy is later work (§11).

### 6.5 Reconciliation (startup and every 5 minutes)
List managed containers. For each `Sandbox` row: container missing → `Status = Stopped` (or `None` if never provisioned); container running → `Running` (health-check); exited → `Suspended`. Containers with no matching row → stop and remove the container, keep the volume, log a warning.

### 6.6 Idle suspend and lifecycle
`SandboxReaper` every minute: a `Running` sandbox whose `LastActiveAt` is older than the agent's `IdleSuspendMinutes`, with no active run, no attached terminal and no live view → `docker stop` → `Suspended`. `Touch` is called by every session call, terminal frame and live-view frame (debounced to once per 30 s). Template revision changes set `updateAvailable`; rebuild replaces the container on next idle if `Otomo:Sandbox:AutoRebuild=true`, otherwise on the user's request.

### 6.7 Port preview
`/api/sandboxes/{id}/ports/{port}/...` proxies HTTP and WebSocket to sandboxd's `/v1/proxy/{port}/...`. Because previewed apps are untrusted and would share otomo's origin, every proxied response gets `Content-Security-Policy: sandbox allow-scripts allow-forms allow-popups allow-modals` (opaque origin: no access to otomo cookies or storage) and `Set-Cookie` headers are stripped. The UI opens previews in a sandboxed iframe or a new tab.

## 7. UI

- **Agent → Sandbox panel**: status badge, start/stop/restart/rebuild, "update available", resources, delete data, logs.
- **Terminal**: xterm.js with fit and web-links addons; session tabs (`main` + new); reconnect on drop; usable full-screen on mobile with an extra-keys bar (Esc, Tab, Ctrl, arrows).
- **File browser**: tree of `/home/agent/workspace`, preview text/images, download, upload by drag and drop.
- **Ports**: list of listening ports with "Open preview".
- **Settings → Sandbox templates**: list, editor (base image picker, Dockerfile fragment editor, setup/startup script editors with an idempotency hint, env vars table, secret env var picker, repos), "Build now" with live log. Example presets in the editor: "PowerShell" (`apt-get install -y powershell` via Microsoft's repo), ".NET SDK", "Rust", "Go".
- **Settings → Sandbox engine**: detected engine, version, endpoint; guidance when missing ("Install Docker Desktop / OrbStack / Podman").

## 8. Configuration & security

| Key | Default |
|---|---|
| `Otomo:Sandbox:Provider` | `Docker` |
| `Otomo:Sandbox:DockerEndpoint` | auto |
| `Otomo:Sandbox:ConnectVia` | auto (`HostPort` / `ContainerNetwork`) |
| `Otomo:Sandbox:BaseImage` | `ghcr.io/<owner>/otomo-sandbox-full:<serverVersion>` |
| `Otomo:Sandbox:AutoRebuild` | `false` |
| `Otomo:Sandbox:DefaultResources` | `{ cpuLimit: 2, memoryMb: 4096, pidsLimit: 1024 }` |

Security model (documented in spec 22's threat model):
- The container is the boundary. Code inside is untrusted; sandboxd has no access to the host.
- No Docker socket, no privileged mode, dropped capabilities, sandboxes cannot reach each other, sandboxd reachable only via loopback or private per-sandbox networks, token auth.
- v1 limitation: template secret env vars are visible to everything in the container. The UI says so next to the secret picker. The egress proxy with placeholders (§11) removes this.
- The server's Docker access is powerful (equivalent to root on the host). Spec 22 documents this for VPS deployments.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| SB-01 | `Otomo.Sandboxd`: AOT project, token auth middleware, `/v1/health`, `/v1/exec` | AOT publish for linux-x64/arm64 succeeds; exec runs as `agent` and enforces timeouts and output limits |
| SB-02 | sandboxd processes API with output files, follow streaming, signals | Process survives the HTTP client disconnecting; output readable from any offset |
| SB-03 | sandboxd files API incl. edit, search (ripgrep), archive up/download with traversal protection | Tests for each endpoint; tar entry `../x` rejected |
| SB-04 | sandboxd PTY via tmux control mode + WebSocket protocol | Interactive `vim` works through a test client; resize applies; reattach shows scrollback |
| SB-05 | `ISandboxSession` client + `FakeSandboxProvider`/`FakeSandboxSession` in TestKit | Client contract tests run against a real sandboxd process on the dev machine (no container) and against the fake |
| SB-06 | `sandbox/images/base` and `full` Dockerfiles, `otomo` helper script; `dev.sh` builds `:dev` | `docker run` of each image answers `/v1/health` with the right capabilities |
| SB-07 | `DockerSandboxProvider`: engine detection, volume/container create with all settings in §6.3, networks (both modes), token copy, start, health wait | Integration test (skipped without Docker): provision → exec `whoami` = `agent` → stop → start → files persist |
| SB-08 | Host bridge: sandboxd listener + framing, server dispatcher with route allowlist and agent-scoped identity | Test: `curl $OTOMO_BRIDGE_URL/bridge/v1/ping` from inside returns the agent ID; `/api/agents` via bridge → 404 |
| SB-09 | Templates: CRUD, revision hashing, image builds with log streaming, built-in `default`, first-time setup with markers, repo cloning with secrets | Changing the setup script changes the revision and reruns setup on rebuild |
| SB-10 | `ISandboxManager`: per-sandbox lock, `EnsureRunningAsync` flow, status events, failure codes | Two concurrent `GetSessionAsync` calls provision once |
| SB-11 | Reconciliation and `SandboxReaper` (idle suspend, image pruning) | Tests with fake provider and `FakeTimeProvider` |
| SB-12 | Server endpoints §5.6 incl. terminal WebSocket relay and port preview proxy with CSP | Integration tests; preview response carries the CSP sandbox header |
| SB-13 | UI: sandbox panel, terminal (xterm.js), file browser, ports, template editor, engine page | Playwright with fake provider; manual test with Docker |
| SB-14 | Docs: sandbox security model and template authoring guide (`docs/guides/sandbox-templates.md`) | Reviewed against §8 |

## 10. Tests

- sandboxd unit/integration tests run the daemon as a local process in a temp home folder.
- Docker integration tests are tagged `[Trait("Category", "Docker")]`, run in CI on Linux runners, skipped elsewhere when no engine is found.
- Security tests: container has no Docker socket; `capsh --print` shows the dropped set; sandboxes on the shared network cannot reach each other's sandboxd.

## 11. Open questions / later

- **Egress proxy with secret placeholders** (as in AgentsInTheCloud): sandboxes get placeholder values; a proxy substitutes real secrets only for allowed hosts; plus per-template egress allowlists.
- Remote sandbox providers (E2B, Daytona, Fly Machines) behind `ISandboxProvider`.
- Volume snapshots/backups as downloadable archives (spec 20 covers manual export).
- GPU passthrough for local models in sandboxes.
