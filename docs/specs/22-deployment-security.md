# 22 — Deployment, CI/CD & security

## 1. Goal & scope

Make otomo easy to run anywhere (VPS, home server, cloud VM, desktop) and safe by default; automate building, testing, staging and releasing with GitHub Actions; and write down the threat model every other spec relies on.

**In scope:** the server container image and compose files, bare-metal install (systemd), reverse proxy and Tailscale guidance, versioning, CI workflows (CI, images, staging, release), release artifacts, the threat model with mitigations, a release security checklist.

**Out of scope:** Kubernetes manifests and managed multi-node hosting (later).

## 2. Depends on

- 01 (`RD-09` CI skeleton), 03, 09 (images), 21 (packaging).

## 3. Concepts

Server mode (glossary). Channels: `edge` (every push to `main`, deployed to staging) and releases (`vX.Y.Z` tags).

## 4. Data model

None.

## 5. Contracts

### 5.1 Server image `ghcr.io/<owner>/otomo-server`
Multi-stage `Dockerfile` at the repo root:
1. `node:22` stage: `npm ci && npm run build` in `web/`.
2. `mcr.microsoft.com/dotnet/sdk:11.0` stage: `dotnet publish src/Otomo.Server.Host -c Release -r linux-<arch> --self-contained false`.
3. Runtime `mcr.microsoft.com/dotnet/aspnet:11.0` (Debian): copy the app and SPA (`/app/wwwroot`); install the native dependencies xberg needs (and OCR backend if enabled); create user `otomo` (uid 10001); `ENV OTOMO__DATADIR=/var/lib/otomo OTOMO__URLS=http://0.0.0.0:8080 OTOMO__SPAROOT=/app/wwwroot`; `VOLUME /var/lib/otomo`; `EXPOSE 8080`; `HEALTHCHECK` on `/health/ready`; `USER otomo`.
Multi-arch: `linux/amd64`, `linux/arm64`. Tags: `edge`, `<version>`, `<major>.<minor>`, `latest` (releases only).

### 5.2 `deploy/docker-compose.yml`

```yaml
services:
  otomo:
    image: ghcr.io/<owner>/otomo-server:latest
    restart: unless-stopped
    ports: ["127.0.0.1:8080:8080"]          # expose via reverse proxy or Tailscale, not directly
    volumes:
      - otomo-data:/var/lib/otomo
      - /var/run/docker.sock:/var/run/docker.sock   # sandboxes (see security notes)
    group_add: ["${DOCKER_GID}"]            # docker socket group
    environment:
      OTOMO__PUBLICBASEURL: https://otomo.example.ts.net
      OTOMO__AUTH__SETUPTOKEN: ${OTOMO_SETUP_TOKEN}
      # OTOMO__DATABASE__PROVIDER: Postgres
      # OTOMO__DATABASE__CONNECTIONSTRING: Host=postgres;Database=otomo;Username=otomo;Password=${PG_PASSWORD}
  postgres:                                  # optional: docker compose --profile postgres up
    profiles: ["postgres"]
    image: pgvector/pgvector:pg17
    volumes: [pg-data:/var/lib/postgresql/data]
    environment: { POSTGRES_DB: otomo, POSTGRES_USER: otomo, POSTGRES_PASSWORD: "${PG_PASSWORD}" }
volumes: { otomo-data: {}, pg-data: {} }
```

The server detects it runs in a container and uses `ContainerNetwork` mode for sandboxes (spec 09 §6.4). Sandbox images are pulled on first use.

### 5.3 Other install paths (docs in `docs/guides/`)
- **Bare metal / VM**: download the self-contained `otomo-server` binary (linux-x64/arm64) from the release; `otomo-server install-service` writes a systemd unit (`User=otomo`, member of `docker`, `ReadWritePaths=/var/lib/otomo`) — or the guide shows the unit file.
- **Tailscale (recommended for mobile access)**: run otomo bound to loopback; `tailscale serve --bg 8080` gives `https://<machine>.<tailnet>.ts.net`; set `PublicBaseUrl` to it; pair phones with the QR code.
- **Reverse proxy**: Caddy example with automatic HTTPS and WebSocket support; set `Otomo:Proxy:Trusted=true`.
- **Desktop**: install the app (spec 21); Docker Desktop / OrbStack / Podman for sandboxes.

### 5.4 Versioning
SemVer. `Version` in `Directory.Build.props` and `web/package.json` are set by the release workflow from the tag; `apiVersion` (spec 03) changes only on breaking API changes; sandbox image tags follow the server version (`Otomo:Sandbox:BaseImage` default uses the server's own version so server and sandboxd match). sandboxd reports its version; the server warns if a sandbox runs an older sandboxd and offers a rebuild.

### 5.5 GitHub Actions workflows (`.github/workflows/`)

| Workflow | Trigger | Jobs |
|---|---|---|
| `ci.yml` | pull requests, pushes | **dotnet** (ubuntu): restore, `dotnet format --verify-no-changes`, build (warnings as errors), unit + integration tests incl. Docker and PostgreSQL categories (Testcontainers), coverage report; **dotnet-os** (windows, macos): build + unit tests; **web**: install, check, lint, unit tests, build; **contract**: OpenAPI drift check, `ef.sh check`; **e2e**: start server with fake provider + built SPA, run Playwright, upload traces on failure; **native** (path-filtered to `src/Otomo.App*`): build Android, Windows, Linux heads (macOS/iOS heads on macos runner) |
| `images.yml` | changes under `sandbox/`, `src/Otomo.Sandboxd/`, pushes to `main`, release tags | build `otomo-sandbox-base` and `-full` (multi-arch, buildx cache), smoke test `/v1/health` in each, push `edge` / version tags |
| `staging.yml` | push to `main` (after `ci` succeeds, `workflow_run`) | build/push `otomo-server:edge`; deploy to the `staging` environment over SSH (`docker compose pull && docker compose up -d`); smoke test `/health/ready` + `/api/meta` version check + login with staging credentials; post status |
| `release.yml` | tag `v*` | verify CI passed for the commit; build/push server + sandbox images with version tags; publish self-contained server binaries (linux-x64, linux-arm64, osx-arm64, win-x64) with SHA-256 sums; build native packages (spec 21 §6.7; signing steps run only when their secrets exist); generate SBOMs (`syft`) and release notes (`git-cliff` from Conventional Commits); create the GitHub Release with all artifacts; optional `production` deploy job gated by environment approval |

Secrets/variables per environment: `STAGING_SSH_HOST`, `STAGING_SSH_KEY`, `STAGING_LOGIN_EMAIL`/`PASSWORD`; optional signing: `WINDOWS_CERT`, `APPLE_*`, `ANDROID_KEYSTORE*`. Dependabot for NuGet, npm, Docker (compose files) and Actions; actions pinned by commit SHA with the version tag in a comment. The **native** job of `ci.yml` is added with spec 21's first head project (NA tasks); until then there is nothing to build. On Linux, CI sets `OTOMO_TESTS_REQUIRE_DOCKER=true` so the PostgreSQL tests fail instead of skipping when the container cannot start; on Windows and macOS runners they skip. `gitleaks-action` needs a `GITLEAKS_LICENSE` secret only when the repository belongs to an organization.

## 6. Behavior — threat model

### 6.1 Assets
Model API keys and other secrets; the user's data (threads, knowledge, artifacts); credentials inside sandboxes (CLI logins, browser profiles); the host machine; the user's accounts reachable through MCP servers and browser sessions.

### 6.2 Actors
The owner (trusted); agents (semi-trusted: they follow instructions but can be manipulated); authors of untrusted content (web pages, documents, emails, MCP servers, skills, packages installed in sandboxes); network attackers.

### 6.3 Threats and mitigations

| # | Threat | Mitigations (spec) |
|---|---|---|
| T1 | Prompt injection from untrusted content makes an agent misuse tools | Untrusted-content delimiting and preamble (06), "memory is context, not permission" (D16), approval policies and block lists in every mode (15), workspace-control always gated (17), no secrets in model context (05/06), sandbox isolation (09) |
| T2 | Agent exfiltrates data via network | v1: approvals for `External` tools, per-agent sandboxes, `web_fetch` SSRF guard (06); later: egress allowlists (09 §11) |
| T3 | Sandbox escape to the host | Dropped capabilities, no privileged mode, no Docker socket in sandboxes, default seccomp, non-root `agent`, per-sandbox networks/ICC off (09); option to configure a hardened runtime (gVisor `runsc`) via `Otomo:Sandbox:Runtime` (documented, later default) |
| T4 | The server's Docker access is root-equivalent on the host | Documented prominently; recommend a dedicated VM/host; rootless Docker or Podman supported (09 §6.1) |
| T5 | Unauthorized access to the server | Loopback bind by default, setup token for fresh installs, rate limits and lockout, HTTPS via proxy/Tailscale, device tokens hashed and revocable (03) |
| T6 | CSRF / XSS in the UI | CSRF header check (03), DOMPurify markdown (19), CSP-sandboxed artifacts and port previews (09, 14), strict CSP for the SPA (`default-src 'self'`; `connect-src` self + configured origins) |
| T7 | Secret leakage | Data Protection encryption, write-only secret APIs, log redaction (02, 18), secrets not exported or backed up without passphrase (05, 20) |
| T8 | Malicious skills, MCP servers or templates | Run only in sandboxes (12, 13), review screens before import, source badges |
| T9 | Supply chain | Pinned dependencies, Dependabot, SHA-pinned actions, SBOMs, image digests in release notes |
| T10 | Data loss | Pre-migration DB backups (02), scheduled encrypted backups (20), volumes persist across rebuilds (09) |
| T11 | Subscription terms violations | Official CLIs only, credentials never touched, ToS notice (08, D4) |
| T12 | Runaway cost | Per-run limits (05/06), usage dashboard (18); budgets later |

### 6.4 Release security checklist (in `docs/guides/release-checklist.md`)
No high/critical vulnerabilities in `dotnet list package --vulnerable` and `npm audit` (or documented exceptions); sandbox image scan (`trivy`) without critical findings; threat-model review for changed areas; secrets scan (`gitleaks`) clean.

## 7. UI

None (docs only). `/api/meta` exposes the version shown in Settings → About.

## 8. Configuration & security

Covered in §5 and §6. Default bind is loopback; the Docker image binds `0.0.0.0:8080` inside the container but the compose file publishes it on `127.0.0.1` only.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| DP-01 ✅ | Server `Dockerfile` (multi-arch), `.dockerignore` | Image runs; `/health/ready` OK; SPA served; runs as non-root |
| DP-02 | `deploy/docker-compose.yml` + `.env.example`; container-network sandbox mode verified | Fresh VPS: `docker compose up -d` → setup → agent with sandbox works |
| DP-03 ✅ (first run of every job on PR #5, §9.1) | `ci.yml` complete per §5.5 | Green on main; e2e traces uploaded on failure |
| DP-04 | `images.yml` for sandbox images | Images pushed with correct tags; health smoke test passes |
| DP-05 | `staging.yml` with SSH deploy and smoke tests | Push to main updates staging within 15 minutes |
| DP-06 | `release.yml`: images, binaries with checksums, native packages, SBOMs, notes | Tagging `v0.1.0` produces a complete GitHub Release |
| DP-07 | Guides: VPS with compose, bare metal + systemd, Tailscale, Caddy, desktop, Postgres, backups/restore | Each guide followed once on a clean machine |
| DP-08 ✅ | `docs/security.md` (threat model from §6) + release checklist | Linked from readme |
| DP-09 ✅ | SPA CSP header and security headers middleware (`X-Content-Type-Options`, `Referrer-Policy`, `Permissions-Policy`) | Headers present; app works under CSP |
| DP-10 ✅ | Dependabot config, actions pinned by SHA, gitleaks in CI | Config merged; CI job passes |

### 9.1 Implementation notes

- **First CI run (DP-03, DP-04, DP-10; spec 21 NA-02).** 2026-12-17, pull request #5 (`ci/m9-first-run` → `main`): the first run of every `ci.yml` job, with `images.yml` on the same pushes. Runs: [1](https://github.com/nor0x/otomo/actions/runs/50068493843), [2](https://github.com/nor0x/otomo/actions/runs/50076409420), [3](https://github.com/nor0x/otomo/actions/runs/50081102445), [4](https://github.com/nor0x/otomo/actions/runs/50093271983), [5](https://github.com/nor0x/otomo/actions/runs/50107520398). What the jobs needed (the native heads: spec 21 §9.1, "First CI builds"):
  - **Secret scan.** gitleaks lists a pull request's commits, which needs `pull-requests: read` (403 without). Its one finding, the made-up `API_TOKEN` the MCP e2e test passes to its stdio server, is listed by fingerprint in `.gitleaksignore`; anything else still fails.
  - **.NET on Windows** (34 failures in run 1). The server wrote YAML and JSON with the host's newline (skill, agent, job and workspace packages, Claude Code's settings, diagnostics), so archives differed per OS: every writer now uses `\n`. Backups copied a live SQLite database without waiting for its lock: the snapshot sets `busy_timeout` on both connections and retries `SQLITE_BUSY`/`SQLITE_LOCKED` up to 5 times. Tests joined sandbox paths with `Path.Combine` (the fake sandbox now joins POSIX paths with `/`) and expected `install-service` to run (it refuses on every OS but Linux, which they now check).
  - **.NET on macOS.** The `install-service` tests, as on Windows.
  - **.NET on Linux.** A race in the fake sandbox: a process showed up in `ProcessCalls` before it was registered, so a test could ask for it too early.
  - **Shutdown on Windows and macOS.** `WebhookTests` failed in runs 2 and 3 with a `TaskCanceledException` from `DurableHarness.StopAsync` once the host's 30-second shutdown timeout passed, and `CrashInjectionTests` (SQLite, fake clock) timed out waiting for its simulated crash. `EfDurableStorage` paused between attempts after a write conflict with `Task.Delay` on the injected `TimeProvider`, which in tests is a `FakeTimeProvider` that nobody advances, so a shutdown commit (which passes no cancellation token) waited forever while it held the write lock. The pause is now in real time; `EfDurableStorageRetryTests` covers it. A second cause showed locally under full CPU load (`WebhookTests` 3 times in 40 runs, and in the local run before run 4): a host stops its hosted services from its own `StopAsync` and again at the end of `RunAsync`, and under `WebApplicationFactory` both happen. The second `DurableHarness.StopAsync` returned at once, so the host disposed the storage, and the semaphore of its write lock, while a phase was still giving its task back; the writers queued on it never woke. Every caller now waits for the same stop (`HarnessTests` "a second stop waits until the running phases have ended"); 40 runs under load passed after it. Run 4 had both .NET runners green with the first fix alone, which was luck rather than proof.
  - **Sandbox images (DP-04).** The amd64 build ran out of disk on `ubuntu-latest`: a "Free disk space" step removes the Android SDK, the runner's .NET, GHC and CodeQL and prunes Docker before Buildx. Both architectures then built and passed their smoke test; nothing is pushed from a pull request.
  - **Idle suspend on Windows and macOS.** `SandboxReaperTests` "idle sandboxes are suspended" failed on both runners (runs 2 and 3) and once in 15 runs locally under full CPU load. The fake sandbox counted the host bridge's connect as activity, which `SandboxdClient` does not (it is otomo's own traffic, like health checks); a bridge loop that connected after the test had moved the clock 29 minutes reset the idle time. The fake now matches the client; 30 runs under load passed after it.
  - **End-to-end (run 4).** `10-sandbox.e2e.ts` failed with a strict-mode violation: the side panel's file browser stays open beside the computer page (by design), so `getByTestId('file-browser')` matched both; run 3's screenshot shows both too. The check now looks in the page's `main`.
  - **Signals on Linux.** `HarnessTests` "signals wake a sleeping task" (on the known-flake list) failed on Linux in runs 4 and 5 with `Closed` instead of `Duplicate`. §6.2 of spec 07 answers `Closed` for a terminal task before it looks for a duplicate key, and the task could complete between the delivered signal and the duplicate the test sends next (7 of 40 runs locally under full CPU load). The woken phase now waits until the duplicate has been checked (0 of 40).
  - **State after run 5.** Every job green but the native Windows row, which stopped on two analyzer errors in the new Windows code (spec 21 §9.1), and .NET on Linux (the signal test above); the next push carries both fixes.
  - **Criteria.** DP-03's "green on main" and DP-04's pushed tags wait for the owner's merge.
- **Server image (DP-01).** The .NET 11 container images have no Debian variant: `mcr.microsoft.com/dotnet/aspnet:11.0` is Ubuntu 26.04 (apt-based), so §5.1's "(Debian)" means that image. The SPA stage uses `node:26-slim` (the Node version CI uses; §5.1 was written with `node:22`). The SPA and SDK stages run on the build platform (`--platform=$BUILDPLATFORM`) and the SDK cross-publishes for `linux-<arch>`, so only the runtime stage runs per architecture. xberg's native libraries (`libxberg_ffi.so`, `libonnxruntime.so.1`) need only libc, libstdc++ and libgcc_s, which the ASP.NET image has; the runtime stage adds `curl` for the `HEALTHCHECK` only. OCR is not in the image: `Otomo:Knowledge:Ocr=auto` finds no Tesseract and turns it off. The OpenAPI document is not regenerated in the image build (`-p:OpenApiGenerateDocuments=false`); it is checked in. Build args: `OTOMO_VERSION`, `OTOMO_COMMIT` (shown in Settings → About), `OTOMO_SANDBOX_IMAGE_REPOSITORY` and `OTOMO_SANDBOX_IMAGE_TAG` (D36). The build context is an allow-list in `.dockerignore`: no tests, fixtures, local data, worktrees, `mockups/` or `.env` files reach the builder. App files are owned by root and read-only for `otomo` (uid/gid 10001); `/var/lib/otomo` is 0750.
- **Setup token in containers (DP-02).** An empty `Otomo:Auth:SetupToken` (what `${OTOMO_SETUP_TOKEN:-}` gives) counts as unset; before, it made the empty string the token and setup worked without one. A generated token is written to stderr (`otomo setup token: …`, `OperatorConsole`) and not to log events, which drop token values (spec 18) and are stored; the log event only says that a token was generated.
- **Compose (DP-02).** `deploy/docker-compose.yml` takes every value from `.env` (`deploy/.env.example`): image, `DOCKER_GID` (required), host port on 127.0.0.1, public base URL, setup token, proxy trust, database provider and connection string, and an optional sandbox image. The Postgres service starts with `COMPOSE_PROFILES=postgres`; `depends_on` is `required: false` so SQLite installs need nothing else. `stop_grace_period: 40s` covers the 30 s shutdown. `deploy/README.md` has the fresh-VPS acceptance checklist. CI's `compose` job builds the image, checks it runs as uid 10001, starts the compose file with it and checks `/health/ready`, the SPA, `/api/meta` and that the sandbox engine is available through the socket.
- **Default sandbox image (DP-04, D36).** The server build names it: `<repository>/otomo-sandbox-full:<tag>` with `edge` for builds from `main` and the server version for releases; without a repository it stays `otomo-sandbox-full:dev`. An empty `Otomo:Sandbox:BaseImage` keeps the default. The base Dockerfile takes `OTOMO_VERSION` so sandboxd reports the release version. The "server warns if a sandbox runs an older sandboxd" part of §5.4 is not built yet.
- **Sandbox images (DP-04).** `sandbox/images/docker-bake.hcl` builds `base` and `full` in one bake; `full` builds `FROM` the `base` target (named context), so no registry or local tag is needed in between. `sandbox/images/smoke-test.sh <image> <capabilities> [version]` starts an image with a throwaway token and checks `/v1/health` (capabilities, version), `401` without the token, and the user `agent`. `images.yml` builds each architecture natively (`ubuntu-24.04`, `ubuntu-24.04-arm`) with the docker CLI only (no new actions), a registry build cache (`buildcache-<arch>` tags) and the smoke test, pushes `sha-<commit>-<arch>` tags, and joins them with `docker buildx imagetools create` into `edge` (main) or `<version>`, `<major>.<minor>`, `latest` (releases; prereleases get only their version), plus `sha-<commit>`. Pull requests build and test without pushing. Since DP-06 a `v*` tag runs it only through `release.yml` (`workflow_call`), and `scripts/release.sh version` decides the release tags (D51). The arm64 runners must be available to the repository (free for public repositories).
- **Staging (DP-05).** Since DP-06 the build and the deployment are the reusable workflows `server-image.yml` and `deploy.yml`, which `release.yml` also calls; the steps below are theirs (D51). `staging.yml` runs after a successful `CI` run of a push to `main` in this repository (or manually on `main`), one deployment at a time. It builds `otomo-server` per architecture the same way (with `OTOMO_SANDBOX_IMAGE_TAG=edge`), checks that each image becomes ready, publishes `edge` and `sha-<commit>`, copies `deploy/docker-compose.yml` to the VM and runs `docker compose pull otomo && docker compose up -d`. Besides §5.5's secrets it needs the environment variable `STAGING_SSH_KNOWN_HOSTS` (host keys are pinned, never scanned), and optionally `STAGING_DEPLOY_DIR` (default `otomo`), `STAGING_PORT` (default 8080) and `STAGING_URL`. The VM's `.env` sets `OTOMO_IMAGE=ghcr.io/<owner>/otomo-server:edge`, and its Docker must be able to pull from ghcr.io (public packages, or `docker login` with a read-only token once). Smoke tests run from the runner through an SSH tunnel to the VM's loopback port, so the staging password never appears on a remote command line: `/health/ready`, `serverVersion` in `/api/meta` equals `Directory.Build.props`, login with the staging account, and `/api/about`'s commit equals the deployed commit. The job summary is the posted status.
- **Native job (NA-02).** `ci.yml` builds the app heads by project file (they are in `otomo.apps.slnx`, not `otomo.slnx`; spec 21 §9.1). `native-changes` decides from `git diff` against the pull request's base or the push's previous commit whether anything under `src/Otomo.App*`, `tests/Otomo.App*`, `otomo.apps.slnx`, `Directory.Build.props`, `Directory.Packages.props`, `global.json` or `ci.yml` changed (manual runs always build), without a path-filter action. `native-spa` builds the SPA once and uploads it; the `native` matrix downloads it and passes it as `OtomoSpaPrebuiltDir`, so npm does not run in the heads. Rows: `linux` (GTK4 head, no workload, also `dotnet format` of Shared, the head and `Otomo.App.Shared.Tests`, and those tests since NA-03) and `android` on ubuntu, `windows` on windows, `ios` and `macos` on macos. Every row except `linux` runs `dotnet workload restore <project>` first; Android installs its SDK dependencies with `InstallAndroidDependencies` and uses the runner's JDK 21. The heads build in Debug (no signing; iOS builds for the simulator); release packages are NA-10.
- **Server binaries and desktop apps (spec 21 NA-06, D40; inputs of DP-06).** A self-contained publish of `Otomo.Server.Host` for a runtime ID (`dotnet publish src/Otomo.Server.Host -c Release -r <rid> --self-contained -p:OpenApiGenerateDocuments=false`, plus `-p:Version`, `-p:SourceRevisionId` and the sandbox image properties as for the image) is a single-file `otomo-server` with its native libraries and `appsettings.json` beside it, so the bare-metal binary of §5.3 is released as an archive of that folder per runtime ID (`tar.gz` for Linux and macOS, `zip` for Windows) with its SHA-256, not as a lone file. The desktop apps bundle the same build: `scripts/publish-desktop.sh <rid> -p:Version=… -p:OtomoSpaPrebuiltDir=<built SPA> -p:OtomoServerPrebuiltDir=<that folder>` gives `artifacts/desktop/<rid>/` (self-contained head, `wwwroot/`, `server/<rid>/`), which NA-10's packaging turns into the §6.7 formats of spec 21; the heads build on their own OS (Windows on Windows, macOS on macOS). Without `OtomoServerPrebuiltDir` the head's publish builds the server itself. Desktop runtime IDs: `linux-x64`, `linux-arm64`, `win-x64`, `win-arm64`, `osx-arm64`, `osx-x64` (those xberg ships for); §5.5's server binaries are `linux-x64`, `linux-arm64`, `osx-arm64` and `win-x64`.
- **App packages (spec 21 NA-10, D45, D46; inputs of DP-06).** The release workflow's native jobs call scripts and add only their own steps (secrets, uploads, sums):
  - **Versions.** `-p:Version=<tag without v>` (or `--version`) is the only input: the heads compute the version shown and the version code from it (D46), and the build stops on a tag of another form (`M.m.p`, `M.m.p-<label>.<n>`).
  - **Linux** (`ubuntu-latest`, and the same steps with `linux-arm64` and the aarch64 runtime, built and checked statically on an x86_64 host but never started on aarch64, spec 21 §9.1): `apt-get install librsvg2-bin desktop-file-utils`; `scripts/package-linux.sh --fetch-tools linux-x64` (pinned `appimagetool` 1.9.1 and type 2 runtime, SHA-256 checked; cache `artifacts/tools/` by the script's hash); `scripts/publish-desktop.sh linux-x64 -p:Version=… -p:OtomoSpaPrebuiltDir=… -p:OtomoServerPrebuiltDir=…`; `scripts/package-linux.sh linux-x64` → `artifacts/packages/otomo-<version>-x86_64.AppImage`. Optionally the headless test against it, `scripts/test-native-linux.sh --appimage <file>`, with the packages spec 21 §9.1 (NA-05, NA-08) names and `fuse3`. Not signed.
  - **Android** (`ubuntu-latest`): `dotnet workload restore src/Otomo.App/Otomo.App.csproj`, the SDK dependencies as in the native CI job, then `ANDROID_HOME=… JAVA_HOME=$JAVA_HOME_21_X64 scripts/package-android.sh --version <version> -- -p:OtomoSpaPrebuiltDir=…`, with `ANDROID_KEYSTORE_BASE64`, `ANDROID_KEYSTORE_PASSWORD`, `ANDROID_KEY_ALIAS` and `ANDROID_KEY_PASSWORD` in the step's environment from the `release` environment's secrets (D46). With them: `otomo-<version>-android.apk` and `.aab`; without them: `otomo-<version>-android-debugkey.apk`; with only some: the step fails.
  - **Secrets** belong to a GitHub environment `release` that only `v*` tags may use; §5.5's `WINDOWS_CERT`, `APPLE_*` and `ANDROID_KEYSTORE*` are the names D46 lists. Never `set -x` in a step that has them.
  - **Sums and notes.** One `SHA256SUMS` over every release asset (`sha256sum` format, so `sha256sum -c SHA256SUMS --ignore-missing` checks a download); the release notes link `docs/guides/installing-apps.md`, which says what unsigned and debug-key packages show.
  - **Windows and macOS** have packaging scripts since 2026-12-17 (`scripts/package-windows.sh`, D62; `scripts/package-macos.sh`, D61), built and checked in the CI's native job (spec 21 §9.1), but `release.yml` does not call them yet: they and iOS (IPA to TestFlight, only with the Apple secrets) are left out of the first release unless DP-06 adds their jobs.
  - `scripts/test-packaging.sh` (version numbers, the AppImage layout, Android signing paths) fits the native CI job's `linux` row once that row has run (spec 21 §9.1, NA-05); `--skip-android` leaves out its two Android Release builds.
- **Release (DP-06, D51, D52).** `release.yml` runs on a `v*` tag; started by hand with a version it is a dry run, which publishes nothing. Its steps are `scripts/release.sh` subcommands, tested by `scripts/test-release.sh` (89 checks since DP-07, no large builds):
  - **Jobs.** `prepare` (the version from the tag, refused unless it is D46's form without build metadata or leading zeros; then `check-ci`). `spa`. `server` per runtime ID on its own OS. `linux-app` (the AppImage, bundling the linux-x64 server from its archive). `android` (the `release` environment on tags only). `sandbox-images` (`images.yml`) and `server-image` (`server-image.yml`) on tags only. `sbom`, `assemble` (`SHA256SUMS`, notes, the artifact `release-<version>`), `publish` (the GitHub Release: draft, upload, publish) and `production` (`deploy.yml`, only with `PRODUCTION_DEPLOY=true` and not for prereleases). The workflow grants nothing (`permissions: {}`), and each job states its own.
  - **"CI passed for the commit"** means a successful `ci.yml` run for the tagged commit, started by a push or by hand. The release waits up to 60 minutes for a running one, and pull-request runs do not count.
  - **Versions** (§5.4). Every building job writes the version into `Directory.Build.props`, `web/package.json` and its lock file in its own checkout (`release.sh set-version`), and passes it as `-p:Version`/`OTOMO_VERSION`. Nothing is committed back.
  - **`/api/meta` reports `M.m.p`** (the assembly version), so a prerelease server shows `0.2.0` for `0.2.0-rc.1`, in `/api/meta` and in Settings → About. The smoke tests compare that part. The default sandbox image uses the full version (D36), so it names the prerelease's own sandbox image. Showing the prerelease label is left open.
  - **Assets** (D52): `otomo-server-<version>-<rid>.tar.gz` (`.zip` for `win-x64`) under one top folder of the same name, reproducible from the same publish folder, with the SPA in `wwwroot/` since DP-07 (D53). Also the AppImage, the Android APK (and AAB), `*.spdx.json` SBOMs of the four binaries, the Linux app and (tags only) the three images by digest, and `SHA256SUMS` over all of them.
  - **Release notes**: install links, the images with digests, the files, then the Conventional Commits since the previous release, grouped by git-cliff (`cliff.toml`).
  - **Tools.** syft 1.57.2, git-cliff 2.14.2 and actionlint 1.7.12 are pinned by SHA-256 in `release.sh` and fetched only by `--fetch-tools` into `artifacts/tools/`. The workflows use no new action. The script runs with macOS's bash 3.2 for the `server` job (no associative arrays), and with Git Bash on Windows.
  - **Not in the first release:** Windows and macOS app packages (scripts exist, not yet release jobs) and iOS, the aarch64 AppImage (built and checked statically, never started on aarch64; D45), the headless app test in CI, and an SBOM of the APK.
  - **Checked locally** (Linux, 2026-12-16): actionlint finds nothing in the six workflows (its shellcheck rule did not run: shellcheck is not installed). `scripts/release.sh dry-run --tag v0.1.0` (the checkout's files unchanged, assets in `artifacts/release/assets/`) built:
    - the linux-x64 server, smoke-tested, 297 MB as a folder and 121 MB as `otomo-server-0.1.0-linux-x64.tar.gz`
    - the AppImage from that archive (153 MB)
    - the debug-key APK (35 MB)
    - SBOMs of the server (73 NuGet packages) and of the app (100)
    - `SHA256SUMS` over the five files, which `sha256sum -c` accepts
    - the notes for the pretend tag (every commit so far, since no tag exists).

    `scripts/test-native-linux.sh --appimage` on that AppImage passed (100 and 36 checks), and so did `scripts/test-packaging.sh` (48, with Android).
  - **Open until a real tag run:** whether an empty environment expression skips the environment (the Android job in a dry run); whether `deploy.yml` reads environment secrets by computed names; the macOS and Windows server jobs (their smoke test under Git Bash and macOS's bash); the arm64 runner; pushing and SBOMs of the images; `gh release create`. DP-06 is done when tagging `v0.1.0` has produced the complete release.
- **Deployment guides (DP-07, D53, D54).** Seven guides in `docs/guides/`, linked from `readme.md` and `deploy/README.md`: `deploy-compose.md` (a VPS with §5.2's compose file), `deploy-bare-metal.md` (the server archive and systemd), `deploy-tailscale.md`, `deploy-caddy.md`, `deploy-desktop.md`, `deploy-postgres.md` and `backup-restore.md`. Every guide keeps the defaults: loopback bind, the setup token, the Docker socket warning (§6.3 T4), HTTPS only through Tailscale or a proxy, and placeholders for every secret. What they needed in the product:
  - **The server archive serves the web UI (D53).** `release.sh server` takes `--spa <built SPA>` and puts it into `wwwroot/` of the archive (21 MB unpacked, 5.6 MB compressed; the linux-x64 archive is 126 MB); `release.yml`'s server jobs download the `release-spa` artifact for it. In server mode an unset `Otomo:SpaRoot` means `<executable folder>/wwwroot` when it has an `index.html`; an empty value means no UI. `release.sh smoke-test` checks that `/` and `/agents` are the archive's `index.html`. `BundleServer.targets` leaves `wwwroot/` out of the desktop apps' bundled server (checked with a scratch MSBuild run).
  - **`otomo-server install-service` (D54)** writes `/etc/systemd/system/otomo.service` (0644) and, only if it is missing, `/etc/otomo/otomo.env` (0600, with a new setup token that is never printed), refuses an existing unit without `--force`, and prints the `useradd` and `systemctl` commands instead of running them. `--print` writes the unit to standard output only. Options: `--name`, `--user`, `--data-dir`, `--urls`, `--docker-group`/`--no-docker`, `--env-file`, `--unit-dir`, `--exec`, `--force`. The unit runs as `otomo` with the `docker` group, `ReadWritePaths` of the data folder only, and the usual hardening; `systemd-analyze security` rates it 1.8 OK. Tests: `InstallServiceTests` (unit and environment file, modes, refusals, warnings, `systemd-analyze verify` when available, the executable's dispatch).
  - **Restore commands.** A backup copied back into the compose volume must belong to uid 10001 (the guide copies it with `docker compose run … --entrypoint tee`; `docker compose cp` makes it root's and the restore cannot open it). On bare metal the restore runs as root and the guide then `chown`s the data folder, because `sudo -u otomo` cannot open the caller's pipe as `/dev/stdin`. The passphrase reaches the restore through standard input in every guide.
  - **Pairing a phone with a server install** goes through Settings → Devices & pairing (spec 03 API-13, D56): "Pair a device" asks for the password again (a pairing code needs a fresh authentication) and shows the code, the `otomo://pair` link and its QR code. `deploy-tailscale.md` points to that page; it first created the link with `curl` and `jq` against `POST /api/devices/pairing`, before the page existed. `scripts/test-guides.sh` still creates a code by API, after `POST /api/auth/confirm`, as the page does. §5.3's "pair phones with the QR code" holds for that page and for the desktop app's This device dialog.
  - **`scripts/test-guides.sh`** runs the guides' commands as written (by exact text, with the run's port in place of 8080), in phases: `docs` (files, links, marked blocks), `compose` (the locally built image), `backup` (SQLite round trip), `tailscale`, `caddy`, `postgres` (the profile and the `pg_dump`/`pg_restore` round trip), `systemd` (the bare-metal guide in a Debian 13 container with systemd as PID 1, rootless Podman). Tailscale and Caddy are checked without accounts or public DNS: Caddy with `tls internal` stands in for `tailscale serve` (an untrusted proxy, `PublicBaseUrl` on `https://…ts.net`, the guide's pairing commands) and for the guide's Caddyfile (redirect, HTTPS, the Secure cookie through `Proxy:Trusted`, a WebSocket `101`). The `compose`, `backup`, `postgres` and `systemd` phases index one knowledge document and find it by a search (also after `down`/`up`, a restore and the restart): the embeddings come from the test-only Fake provider (model `embed`), turned on only by the script's own `docker-compose.override.yml` and systemd drop-in, never by a guide; in the postgres phase otomo creates `otomo_knowledge` itself and the dump and restore carry the real knowledge base. It needs Docker, Podman, curl, jq, openssl and python3, and uses the base images of `Dockerfile`, `caddy:2.11-alpine` (by digest) and `debian:trixie-slim`.
  - **Checked locally** (Linux, 2026-12-16): every phase of `scripts/test-guides.sh` passed (121 checks). Again after D56 changed the Tailscale phase (the guide points to Settings → Devices & pairing; the code comes after `POST /api/auth/confirm`): every phase passed (119 checks), nothing to fix.
  - **Open until each guide has been followed on a clean machine** (the acceptance; rehearsed in local VMs, below): a real VPS with a public address (compose and bare metal, Ubuntu or Debian), where the rehearsal's steps are repeated: PostgreSQL with a real knowledge base on an existing PostgreSQL server, the restore of a backup moved between machines and sandboxes started by the systemd service through the Docker socket; `tailscale serve` with a real tailnet and a phone paired over it, Caddy with a real domain and ACME, the desktop guide on a fresh desktop, linux-arm64, and the Windows runner's `$RUNNER_TEMP` path in `release.yml`'s server job.
- **Clean-machine rehearsal (DP-02, DP-07).** 2026-12-17, in local KVM VMs: Debian 13.8 genericcloud (kernel 6.12, 2 vCPUs, 4 GB, 30 GB), run by QEMU in a container with user-mode networking, so nothing was published on the host. Docker Engine 29.10.2 and Compose 5.8.1 came from Docker's apt repository. The server image was built from the checkout, the archive came from `release.sh dry-run --skip-android`, and the sandbox image was `otomo-sandbox-full:ci`. This is a rehearsal, not the acceptance: there is no public address, registry or `v0.1.0` tag.
  - **How it was driven.** The UI steps went through the API the SPA uses (setup, sign-in, an agent from a template, sandbox start, the terminal's WebSocket). The test-only Fake provider supplied one scripted model with a `shell` call and the `embed` model, turned on by a compose override file or by lines in `otomo.env`.
  - **Compose: all nine steps of `deploy/README.md`'s checklist passed after one fix.**
    - `otomo` was healthy, `Healthy` answered on `127.0.0.1:8080` only, and the token came from the logs. Setup without it answered 403.
    - A Coder agent's sandbox reached `Running`. `whoami; echo ok` gave `agent` and `ok` in the terminal and through the agent's `shell` tool.
    - No sandbox port was published, and the server's container joined `otomo-sbx-…-net`. `restart` kept everything.
    - **Found:** after `docker compose down` and `up`, the new server container was not connected to the running sandbox's network. The sandbox stayed `Provisioning` and failed with `health_timeout`. Fixed in `DockerSandboxProvider` (spec 09 §9.1).
    - The guide's update path (a new `OTOMO_IMAGE`, then `docker compose up -d`) moved to the fixed image, and `down`/`up` then passed.
  - **Bare metal: the guide's commands as written.**
    - The guide's apt command picked `libicu76`. `sha256sum -c SHA256SUMS --ignore-missing` checked the archive, and `/opt/otomo` belongs to root.
    - `install-service`, `useradd` and `enable --now` worked. The service runs as `otomo` with the `docker` group, the unit is 0644, the environment file 0600 and the data folder `otomo:otomo` 0750. `systemd-analyze security` rated the unit 1.8.
    - The service started a sandbox through the socket (HostPort, published on `127.0.0.1` only). The terminal and the agent's `shell` call worked.
    - After a real reboot the service came back, and the `Suspended` sandbox started again with its files. §5's update command replaced the program folder.
  - **PostgreSQL and a restore moved between machines.**
    - PostgreSQL 17.12 and pgvector 0.8.0 came from Debian's archive. With the guide's SQL and environment lines, migrations created 50 tables, and `vector` is in `otomo_knowledge`.
    - **Found:** no document could be indexed in the server image or under the unit. LiteGraph creates `./backups/` in the working directory (`/app`, `/opt/otomo`), which is read-only there. Fixed (spec 11 §9.1). Afterwards compose (SQLite) and bare metal (PostgreSQL) indexed a document embedded by the fake `embed` model and found it by search.
    - The bare-metal VM made a backup with a passphrase (1.8 KB: files and keys) and `pg_dump`s of both databases. They were copied to a third VM without Docker and with a fresh PostgreSQL. There the guide's restore ran: a wrong passphrase was refused (exit code 1), then the restore, `chown`, `dropdb`/`createdb -O otomo`, the `vector` extension, and `pg_restore` of both databases.
    - Afterwards the owner signed in. The agent, its thread, the secret, the knowledge document with its file and its pgvector search, and the same key ring were back.
  - **Guide fixes.**
    - Compose: Docker's install guide alone leaves `docker compose` with "permission denied", so the user needs the `docker` group from Docker's post-installation steps. The setup token is printed at every start, also after setup, where the guide said "until setup is done"; the logs then hold several tokens, and the last one is current.
    - Bare metal: without Docker, the default unit fails with `216/GROUP` (`install-service` warns), so the guide now says `--no-docker`.
    - PostgreSQL: Debian 13 has `postgresql-17-pgvector` in its own archive. Ubuntu 24.04 has only `postgresql-16-pgvector`, and its ICU is `libicu74`, which the guide's apt command picks (checked in a container).
  - **Deviations from the guides.** The files were copied from the checkout, and the images were loaded with `docker save | docker load`, since there is no tag and no registry. `OTOMO_IMAGE` and `OTOMO_SANDBOX_IMAGE` named local tags, the Fake provider was turned on, and no browser was used.
  - **Noticed, not changed.**
    - After the restore onto a machine without a container engine, the agent still shows its sandbox as `Running`: the old machine's status, which nothing reconciles there (sandboxes are not in backups).
    - In server mode the server prints a new setup token at every start, also after setup (spec 03 §5.5 does not say otherwise). Skipping it once setup is done would be a behavior change.
- **Security headers (DP-09).** Middleware right after forwarded headers adds, to every response that does not set them itself, `X-Content-Type-Options: nosniff`, `Referrer-Policy: same-origin` (not `no-referrer`, which makes browsers send `Origin: null` on same-origin POSTs) and a `Permissions-Policy` that turns off camera, microphone, geolocation, payment, USB and similar features (fullscreen and passkeys stay `self`). A Content-Security-Policy is added only where the endpoint set none: HTML gets the SPA policy below, JSON gets `default-src 'none'; frame-ancestors 'none'`, everything else (scripts, styles, images, downloads) none. Endpoints that serve untrusted content keep their own `sandbox` policies (artifact files, uploads, skill files, sandbox files, port previews). `/api/docs` (Scalar, development) gets no CSP.
- **The SPA's CSP (DP-09).** `default-src 'self'`; `script-src 'self'` plus the SHA-256 of each inline `<script>` in the served `index.html` (SvelteKit's bootstrap; read again when the file changes), never `'unsafe-inline'` or `'unsafe-eval'` for scripts; `style-src 'self' 'unsafe-inline'` (Svelte transitions, xterm.js, vega-embed and bits-ui write `<style>` elements and style attributes); `img-src 'self' data: blob:` (file and screenshot previews are blob URLs; icons and charts use data URLs; external images in markdown are already removed by the sanitizer); `font-src 'self' data:` (Vite inlines small fonts such as KaTeX's as data URLs); `connect-src 'self' ws://<host> wss://<host>` plus `Otomo:Cors:AllowedOrigins` (SignalR, terminal and live-view WebSockets; not every browser lets `'self'` match `ws:`); `media-src 'self' blob:`; `worker-src 'self'` (pdf.js worker); `frame-src 'self'` (artifact previews and port previews, which are sandboxed by their own CSP); `object-src 'none'`; `base-uri 'self'`; `form-action 'self'`; `frame-ancestors 'none'`; `manifest-src 'self'`. No script needs `'unsafe-eval'` or `'wasm-unsafe-eval'`: Shiki uses its JavaScript regex engine instead of the Oniguruma WebAssembly one (`markdown/enhance.ts`), vega-embed runs with its expression interpreter (`ast: true`), and pdf.js 6 does not evaluate fonts as code. Every Playwright test fails on a CSP violation (`web/tests/e2e/fixtures.ts`); `24-security-headers.e2e.ts` renders code, math and a diagram and checks that a blocked script is noticed. Found on the way and fixed: DOMPurify (`SAFE_FOR_XML`) removes attribute values containing `-->` or `]>`, which emptied the mermaid and math placeholders' source attributes (diagrams with arrows did not render, with or without the CSP); the placeholders now carry their source as text only. Native apps load the SPA from their own bundle (spec 21); their web host sends this policy with the bundled `index.html`, with `'self'` as the bundled origin and the active server's origin in `connect-src` (D38), and none of the other headers.

## 10. Tests

- The workflows are tested by running them (staging deploy on a test VM first).
- A compose-based smoke test in CI (`docker compose -f deploy/docker-compose.yml up` with the just-built image, then `/health/ready`).

## 11. Open questions / later

- Helm chart / Kubernetes deployment (requires a remote sandbox provider or Docker-in-Kubernetes alternative).
- Hosted "otomo cloud" offering.
- gVisor as the default sandbox runtime on Linux servers.
