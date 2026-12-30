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
   - env: template `EnvVars`, resolved `SecretEnvVars` (decrypted at create time, v1 limitation — §8; an agent's own secret variables are not here but per command, spec 32), `OTOMO_BRIDGE_URL`, `OTOMO_AGENT_ID`, `OTOMO_SANDBOX_ID`;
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
| SB-01 ✅ | `Otomo.Sandboxd`: AOT project, token auth middleware, `/v1/health`, `/v1/exec` | AOT publish for linux-x64/arm64 succeeds; exec runs as `agent` and enforces timeouts and output limits |
| SB-02 ✅ | sandboxd processes API with output files, follow streaming, signals | Process survives the HTTP client disconnecting; output readable from any offset |
| SB-03 ✅ | sandboxd files API incl. edit, search (ripgrep), archive up/download with traversal protection | Tests for each endpoint; tar entry `../x` rejected |
| SB-04 ✅ | sandboxd PTY via tmux control mode + WebSocket protocol | Interactive `vim` works through a test client; resize applies; reattach shows scrollback |
| SB-05 ✅ | `ISandboxSession` client + `FakeSandboxProvider`/`FakeSandboxSession` in TestKit | Client contract tests run against a real sandboxd process on the dev machine (no container) and against the fake |
| SB-06 ✅ | `sandbox/images/base` and `full` Dockerfiles, `otomo` helper script; `dev.sh` builds `:dev` | `docker run` of each image answers `/v1/health` with the right capabilities |
| SB-07 ✅ | `DockerSandboxProvider`: engine detection, volume/container create with all settings in §6.3, networks (both modes), token copy, start, health wait | Integration test (skipped without Docker): provision → exec `whoami` = `agent` → stop → start → files persist |
| SB-08 ✅ | Host bridge: sandboxd listener + framing, server dispatcher with route allowlist and agent-scoped identity | Test: `curl $OTOMO_BRIDGE_URL/bridge/v1/ping` from inside returns the agent ID; `/api/agents` via bridge → 404 |
| SB-09 ✅ | Templates: CRUD, revision hashing, image builds with log streaming, built-in `default`, first-time setup with markers, repo cloning with secrets | Changing the setup script changes the revision and reruns setup on rebuild |
| SB-10 ✅ | `ISandboxManager`: per-sandbox lock, `EnsureRunningAsync` flow, status events, failure codes | Two concurrent `GetSessionAsync` calls provision once |
| SB-11 ✅ | Reconciliation and `SandboxReaper` (idle suspend, image pruning) | Tests with fake provider and `FakeTimeProvider` |
| SB-12 ✅ | Server endpoints §5.6 incl. terminal WebSocket relay and port preview proxy with CSP | Integration tests; preview response carries the CSP sandbox header |
| SB-13 ✅ | UI: sandbox panel, terminal (xterm.js), file browser, ports, template editor, engine page | Playwright with fake provider; manual test with Docker |
| SB-14 ✅ | Docs: sandbox security model and template authoring guide (`docs/guides/sandbox-templates.md`) | Reviewed against §8 |

### 9.1 Implementation notes

- **sandboxd endpoints** are plain `RequestDelegate`s (the request delegate generator is off: it does not support every shape used under Native AOT); JSON uses the source-generated `SandboxdJsonContext` from `src/Otomo.Sandbox/Contracts/SandboxdContracts.cs`, compiled into both sandboxd and `Otomo.Sandbox`. Errors are `{ errorCode, message }` with the status codes listed in §5.2.
- **Publishing**: `scripts/publish-sandboxd.sh [x64] [arm64]` publishes both RIDs through the `sandboxd` stage of `sandbox/images/base/Dockerfile` (clang + the cross toolchain run inside the .NET SDK image; build context is the repository root), so no host toolchain is needed. Output goes to `artifacts/sandboxd/linux-<arch>/`.
- **Processes** start through `setsid`, so a process ID is its process group and signals and timeouts reach the whole tree. Exec timeouts kill the group; an exec or process counts as ended when the main process exits and its output pipes drain, or 2 s after exit when a leftover background child still holds them. Process IDs are `p` + 16 hex digits; `meta.json` lets sandboxd list processes of earlier daemon runs. `POST /v1/processes/{id}/stdin?close=true` closes stdin after writing.
- **Files**: `GET /v1/files/list` returns the array and sets `X-Truncated: true` when it stopped at 5,000 entries. `PUT /v1/files/content` writes atomically (temp file + rename) and keeps the existing mode unless `mode` is given. Archive uploads are spooled to a temp file and every entry (names and link targets) is checked before anything is extracted, so a rejected archive leaves nothing behind (`400 archive_entry_outside_path`).
- **Terminals**: one tmux server per sandbox on the socket `~/.otomo/tmux.sock` (history 20,000 lines, status bar off); tmux targets use `=<session>:`. The session command is wrapped so its exit code lands in `~/.otomo/pty/<session>.exit`, which feeds the `exit` control frame. The custom command is kept in the tmux user option `@otomo-command` for `GET /v1/pty`.
- **Port proxy** strips hop-by-hop headers and `Authorization` (the sandboxd token never reaches apps in the sandbox).
- **Client and provider contracts** extend §5.1: `ISandboxSession` also has `HealthAsync`, `ListProcessesAsync`, `WriteProcessStdinAsync`, `DeleteFileAsync`, terminal (`ListTerminalsAsync`, `KillTerminalAsync`, `ConnectTerminalAsync`) and proxy (`ProxyAsync`, `ConnectProxyWebSocketAsync`) calls the server endpoints need; `ListAsync` returns `FileListing(entries, truncated)`. `ISandboxProvider.EnsureRunningAsync` takes a `SandboxLaunch` (hostname, resolved environment incl. decrypted secrets, recreate flag), and the provider also has `ListTemplateImagesAsync`, `RemoveImageAsync` (image pruning), `OpenSession` and `GetVolumeSizeAsync`. Errors from sandboxd become `OtomoException`s with sandboxd's error code; an unreachable sandboxd or a rejected token is `503 sandbox_unavailable` (the token is never in the message).
- **Images**: the base image adds `vim-nox` (the SB-04 terminal test runs vim in it), `libcap2-bin` (the §10 `capsh` check), `procps`, `psmisc`, `file`, `less` and an `en_US.UTF-8` locale. `python-pptx` is not packaged by Debian and is installed with pip; the other Python libraries come from Debian. `uv` is copied from its official image. `/etc/profile.d/otomo-path.sh` keeps `/usr/sbin` and `~/.local/bin` on PATH for login shells (Debian's `/etc/profile` drops them, and sandboxd runs `bash -lc`). The full image uses Debian's Chromium with the Playwright npm package (no browser download, `OTOMO_CHROMIUM=/usr/bin/chromium`), `openbox` as window manager, and LibreOffice Writer/Calc/Impress; the screen streamer arrives with spec 10.
- **Default base image**: spec 22 has not named the registry owner yet, so `Otomo:Sandbox:BaseImage` defaults to `otomo-sandbox-full:dev` (built by `dev.sh`). Installs that pull published images set it. Since spec 22 DP-04 the server build names its default (D36): `<repository>/otomo-sandbox-full:<edge or version>` for published builds, `otomo-sandbox-full:dev` otherwise.
- **Names**: `<id:N12>` and `<templateId:N8>` take the **last** 12 / 8 hex digits of the ID. The first digits of a version-7 ID are its timestamp, so IDs created in the same millisecond would share them. The per-sandbox network is `otomo-sbx-<id:N12>-net`.
- **Docker provider**:
  - Docker.DotNet talks to Docker or Podman through the first endpoint that answers (§6.1). Sockets that do not exist are skipped. While no engine answers, calls fail with `503 sandbox_engine_unavailable`.
  - Every step looks objects up by name, so a rerun after a crash continues where it stopped. For example, a container that already exists is reused when creating it returns a conflict.
  - The token reaches the container as a tar extracted to `/run` before the first start: `otomo/` (0700) and `otomo/token` (0400), both uid 1000.
  - A missing base image is pulled; pull failures are reported as `image_build_failed`. The container's env is the template `EnvVars`, then `SandboxLaunch.Environment` (resolved secrets, agent values), then `OTOMO_SANDBOX_ID`, `OTOMO_AGENT_ID` and `OTOMO_BRIDGE_URL`.
  - ContainerNetwork mode is chosen when `/.dockerenv` or `/run/.containerenv` exists. The server container is `Otomo:Sandbox:ServerContainer`, or else the host name (Docker sets it to the container ID).
  - The server's container is connected to a sandbox's network also when the sandbox's container already exists, not only when it is created: `docker compose down` and `up`, or an image update, give the server a new container while the sandboxes keep running, and before this fix their status stayed `Provisioning` until the health check failed (`health_timeout`). Found in spec 22's DP-02 rehearsal (2026-12-17); test `Container_network_mode_connects_a_new_server_container_to_an_existing_sandbox`.
  - Volume sizes are not reported in v1, because Docker only gives them through the slow `system df`.
- **Host bridge framing**:
  - A body chunk is a text frame `{ type: "body", id }` followed immediately by one binary frame. Both sides send the pair under one lock.
  - sandboxd accepts one server connection at a time; a new connection replaces the old one. Without a connection, the bridge listener answers `503 bridge_unavailable`.
  - The server does not pass bridge requests to its HTTP pipeline. `BridgeDispatcher` allows only `/mcp`, `/mcp/*` and `/bridge/v1/*`, and only normalized paths. Each request goes to a registered `IBridgeRoute` with a `BridgeIdentity` (workspace, agent, sandbox), never a user. Anything else is `404 not_found`.
  - v1 registers `GET /bridge/v1/ping` (`{ agentId, sandboxId }`). Specs 13, 14 and 15 add routes for `/mcp`, `publish` and `ask`; until then `otomo publish` and `otomo ask` get 404.
  - `BridgeHub` keeps one connection per running sandbox and reconnects with a 1, 2, 5, 10, 30 s backoff.
- **Templates (SB-09)**:
  - `Revision` hashes only what reaches the sandbox: base image, Dockerfile fragment, setup and startup scripts, env vars, secret env var references and repos (line endings normalized, dictionaries sorted). Name and description are left out, so renaming a template does not offer a rebuild. This narrows spec 02 §4.6 ("the above") on purpose.
  - The request takes secret env vars as `{ secretId }` (an existing secret) or `{ value }` (stored as a new secret named `SANDBOX_<TEMPLATE>_<NAME>`); an update with neither keeps the current secret. Repos take `secretId` or a new `token` the same way. Secrets a template created (their description names the template) are deleted when the template stops using them or is deleted; picked secrets are left alone. Values are never returned.
  - Validation: env names `[A-Za-z_][A-Za-z0-9_]*`, the `OTOMO_` prefix is reserved; repo URLs are `https://`, `ssh://` or `git@host:path`; repo paths are relative to the workspace without `..`. Deleting a template that agents, sandboxes or the workspace default use is `409 in_use` with `usedBy`.
  - The built-in `default` template (ID `WellKnownIds.DefaultSandboxTemplate`) is seeded and updated on every start with `Otomo:Sandbox:BaseImage`; `PUT`/`DELETE` on it are `409 template_read_only`. `POST …/copy` makes an editable copy named `<name> (copy)` that shares secret references.
  - `POST …/build` returns `202 { templateId, revision, alreadyRunning }` (`503 sandbox_unavailable` without an engine). Lines go to the log (category `Sandbox.Build`) and to the workspace topic as `sandboxTemplate.buildLog { templateId, line }`, then `sandboxTemplate.buildFinished { templateId, ok, imageTag, built, errorCode?, error? }`. One build per template runs at a time.
  - First-time setup (`SandboxSetup`): scripts are written to `~/.otomo/setup-<revision>.sh` / `~/.otomo/startup.sh` and run with `bash` as `agent`. Repos are cloned before the setup script, skipped when `<path>/.git` exists. A repo credential reaches git only through the environment of its clone command (`GIT_ASKPASS` pointing to a one-shot helper in `~/.otomo/` that echoes `$OTOMO_GIT_TOKEN`; the helper holds no secret and is deleted afterwards). Setup output is redacted against every repo credential before it is logged. A failed startup script is logged and the sandbox stays usable.
- **Manager (SB-10)**: `SandboxManager` (server, singleton) implements `ISandboxManager`.
  - One `SemaphoreSlim` per sandbox. A live session is reused after a 5 s health check; otherwise the manager provisions.
  - The intent is saved first (`Provisioning`, errors cleared), then the provider ensures the container, setup and the startup script run, the bridge opens, and the row becomes `Running` with `ProviderRef`, `HostPort`, `ImageTag`, `TemplateRevision` and `LastActiveAt`.
  - Provisioning is not memoized in the calling durable task. Every step converges on deterministic names, and the sandbox can change between reruns (stop, delete, reaper), so a memoized result would be stale. A tool task that reruns after a crash simply ensures again (spec 07 §3 "safe to rerun").
  - `sandbox.status` carries `{ sandboxId, agentId, status, stage?, errorCode? }`. `stage` is one of `SandboxStages` while provisioning.
  - Failures set `Failed` with `LastErrorCode`/`LastErrorMessage` and throw `503 sandbox_unavailable` with `details.reason` = the code. Configuration problems pass through unchanged: `409 sandbox_disabled` (the agent's sandbox is off), `409 template_not_found`, `400 model_key_in_sandbox`. A caller that cancels leaves the row `Stopped`.
  - Secret env vars are decrypted at launch. A secret that is a model provider connection's API key is refused, so model keys never reach a sandbox (D5). The launch also sets `OTOMO_TEMPLATE_REVISION`.
  - `Touch` runs through the session's activity callback (`ISandboxProvider.OpenSession(…, onActivity)`). It writes `LastActiveAt` at most every 30 s per sandbox.
  - `StopAsync(id, Stopped|Suspended)` and `DeleteDataAsync` take the same lock. Delete data resets the row to `None`, so it follows the agent's current template and resources again.
- **Engine state**: `SandboxEngine` keeps the last `EngineStatus`. `SandboxEngineMonitor` checks it at startup, before requests are served, and then every minute. `/api/meta` `features.sandbox`, the runtime's tool filter and agent validation read it: `available` only when an engine answers, `disabled` with `Provider=None`, `unavailable` otherwise. `features.browser` stays `unavailable` until spec 10.
- **Fake provider switch**: `Otomo:Testing:EnableFakeSandbox=true` registers `FakeSandboxProvider` instead of Docker, for server tests and the Playwright suite. It is a testing-only key like `Otomo:Testing:EnableFakeProvider` and must never be set outside tests. This is why `FakeSandboxProvider`/`FakeSandboxSession` live in `src/Otomo.Sandbox/Fake/` instead of TestKit (SB-05).
- **Install identity**: every engine object otomo creates (container, volume, network, template image) also gets `io.otomo.instance=<id>`. The ID is created once in `DataDir/sandboxes/instance-id`. Listing for reconciliation and pruning filters on it, so two installs on one engine (or the test suite next to a dev server) never treat each other's containers as orphans.
- **Reconciliation and reaper (SB-11)**: `SandboxReaper` is one hosted service. It reconciles at startup and every 5 minutes, and sweeps every minute. It is registered after the startup service, so it runs only on a migrated database.
  - Reconciliation, by container state:
    - Missing → `Stopped` (`Failed` and `None` rows stay as they are).
    - Running → `EnsureRunningAsync`: a health check for a live session, or after a server restart, adopting the container (session and bridge reopen; setup is skipped because of its marker, and the startup script only runs when the call really started the container — `SandboxRuntimeInfo.Started`).
    - Exited → `Suspended` if the row said `Running`/`Provisioning`/`Deleting`. A row the user stopped stays `Stopped`.
    - A container whose sandbox ID has no row in any workspace is removed; its volume is kept. The reaper reads rows across workspaces for this.
  - Health checks, the bridge connection and screen snapshots (`GET /v1/screen/snapshot`, spec 26 §6.8) do not count as activity (`Touch`).
  - Idle suspend skips sandboxes whose agent has a `Queued` or `Running` run, or that have an attached client (`SandboxManager.Attach`, used by the terminal relay). `WaitingForInput` does not keep a sandbox up.
  - With `AutoRebuild`, an idle sandbox whose template revision changed is suspended **and its container removed**. The next use creates the container from the current revision, and its setup runs then. Without it, the container keeps its revision until the user rebuilds, and setup of a newer revision does not run in an older container.
  - Images: template images (this install's) that no sandbox row, container or current template revision uses are removed after 7 days unused. The "unused since" time is kept in memory, so a server restart starts the 7 days again.
- **Server endpoints (SB-12)**:
  - `GET /api/sandboxes` is a plain list (one sandbox per agent) with an optional `?agentId=` filter, which the agent pages use. `GET /api/sandboxes/{id}` returns `{ sandbox, capabilities?, hostPort, imageTag, templateRevision, currentTemplateRevision, live }`; `capabilities` come from a health check when the sandbox runs.
  - `start`/`stop`/`restart`/`rebuild` check the sandbox (404), the agent's sandbox switch (`409 sandbox_disabled`, except for stop) and the engine (`503 sandbox_unavailable`), then answer 202 and run in the background, one command per sandbox at a time. `DELETE …/data` is synchronous (`204`).
  - File, terminal, port and export calls start a stopped sandbox: opening them counts as a use. `files?path=&depth=` (depth 1–5, default the workspace). `files/content` is capped at 50 MB (`413 file_too_large`; export instead). Sandbox files are untrusted, so inline responses carry `Content-Security-Policy: sandbox; default-src 'none'; …` and `nosniff`, and HTML, SVG, XML and JavaScript are sent as `text/plain`. `download=true` is an attachment.
  - Terminal WebSocket: session names match `[A-Za-z0-9_-]{1,32}`; `cols`/`rows` are clamped (10–500 × 5–200). Browsers must send an `Origin` that is otomo's own host, a native app origin or `Otomo:Cors:AllowedOrigins` (`403 origin_not_allowed`), so another site cannot open a terminal. The relay holds a `SandboxManager.Attach` lease and touches the sandbox on every frame.
  - Port preview handles any method and WebSockets, and is left out of the OpenAPI document. It never forwards otomo's `Cookie`, `Authorization`, `X-Otomo-Client` or `X-Forwarded-*` headers to the app. It drops the app's `Set-Cookie` and `Content-Security-Policy` and sets `Content-Security-Policy: sandbox allow-scripts allow-forms allow-popups allow-modals` and `nosniff`. sandboxd's own ports (7000, 7001) are `400 invalid_port`. `…/ports/{port}` without a trailing slash redirects to `…/ports/{port}/`, so the app's relative links resolve.
  - `GET …/logs` pages `LogEvent`s with the sandbox's ID, newest first (the cursor is the log ID). `POST …/export` streams `<agent-slug>-sandbox.tar`.
  - Redaction: the manager redacts every secret value it revealed for a sandbox (secret env vars and repo credentials) from setup output, logs and `LastErrorMessage`, which the API returns. Values only reach the container's environment (the v1 limitation in §8: `docker inspect` shows them).
- **Listening ports**: sandboxd lists only ports the preview can reach (it connects to `127.0.0.1`): IPv4 listeners bound to `0.0.0.0` or `127.0.0.1`, and IPv6 listeners. This leaves out Docker's embedded DNS resolver, which listens on `127.0.0.11` in user-defined networks.
- **Known limitation, port preview (open, found in the SB-13 manual test with Docker)**: the preview document has an opaque origin (`CSP: sandbox`), so the browser sends its subresource requests (`<link>`, `<script>`, `fetch`) without otomo's `SameSite=Lax` cookie. They get `401` and Chromium's ORB blocks them. Only a single HTML page with no subresources renders. Native apps (bearer token) cannot open previews in a browser tab at all. A fix needs a decision: either a short-lived preview capability in the URL path, scoped to one sandbox and port (proposed), or a separate preview origin.
- **UI (SB-13)** (`web/src/lib/components/sandbox/`, `web/src/lib/api/sandboxes.ts`):
  - The agent's computer is `/agents/[id]/computer/[[tab]]` (spec 19 route table): the sandbox panel (status, start/stop/restart/rebuild, "update available", resources, export with the credentials warning, delete data, logs) above Terminal, Files and Ports tabs. The browser live view tab comes with spec 10.
  - The right panel shows the terminal or files of an agent's sandbox (`shell.openSandbox(agentId, tab)`): `/terminal`, `/files` and the chat header's "Open terminal" button open it; the header's Computer button opens the computer page. Without an engine, or when the agent has no sandbox, these views say so and link to Settings → Sandbox engine or the agent's Sandbox section.
  - Terminal: xterm.js (`@xterm/xterm` with the fit and web-links addons, loaded on demand). Session tabs: `main` plus `shell-N`; only the active tab is attached, the others keep running in tmux; closing a tab kills its session. A dropped connection reattaches with the hub's back-off, and the screen is reset on attach because sandboxd replays the scrollback. Touch screens get an extra-keys bar (Esc, Tab, Ctrl, arrows). Links open in a new tab without an opener.
  - Files start at `/home/agent/workspace` and can walk up to `/`. Text (including HTML and SVG) is shown as text and images as blob URLs, up to 1 MB; nothing from the sandbox is rendered as a page. Upload is by button or drag and drop into the current folder; the upload route accepts any `Content-Type`.
  - Ports refresh every 5 s; "Open preview" opens the preview path in a new tab with `noopener`.
  - Settings → Sandbox templates: list, and the editor at `?template=<id>` (`new`). Built-ins are read-only with "Copy". Base image is free text with suggestions from existing templates. Example presets (PowerShell, .NET SDK, Rust, Go) are appended to the Dockerfile fragment and install outside `/home/agent`. Secret env vars are a name plus a write-only value (the API has no secret list yet; the stored value shows its hint); the warning that the values are visible inside the container sits right above the rows. "Build now" shows the live log from `sandboxTemplate.buildLog`.
  - Settings → Sandbox engine and onboarding step 2 share `engine-status.svelte`; "Check again" calls `GET /api/sandbox/engine`.
  - Agent editor → Sandbox & browser: enable, template (null = the default template), CPUs, memory, max processes, idle suspend, and the sandbox panel once the saved version has the sandbox on. Disk quota (`DiskGb`) is not editable because the Docker provider does not enforce it. Browser settings come with spec 10.
  - Playwright (`10-sandbox.e2e.ts`) runs against the fake sandbox engine (`scripts/e2e-server.sh` sets `Otomo:Sandbox:Provider=Docker` and `Otomo:Testing:EnableFakeSandbox=true`), so onboarding now sees `available`.
- **Tests**: sandboxd tests run the daemon as a local process (`SandboxdProcess`) and are Linux-only (they skip on the Windows and macOS CI legs). The SB-05 contract tests (`SandboxSessionContractTests`) run unchanged against the real sandboxd and `FakeSandboxSession`. The SB-04 `vim` test needs `/usr/bin/vim` on the machine and fails without it (it is not skipped); a Docker test runs the same scenario against the base image, which ships vim.

## 10. Tests

- sandboxd unit/integration tests run the daemon as a local process in a temp home folder.
- Docker integration tests are tagged `[Trait("Category", "Docker")]`, run in CI on Linux runners, skipped elsewhere when no engine is found.
- Security tests: container has no Docker socket; `capsh --print` shows the dropped set; sandboxes on the shared network cannot reach each other's sandboxd.

## 11. Open questions / later

- **Egress proxy with secret placeholders** (as in AgentsInTheCloud): sandboxes get placeholder values; a proxy substitutes real secrets only for allowed hosts; plus per-template egress allowlists.
- Remote sandbox providers (E2B, Daytona, Fly Machines) behind `ISandboxProvider`.
- Volume snapshots/backups as downloadable archives (spec 20 covers manual export).
- GPU passthrough for local models in sandboxes.
