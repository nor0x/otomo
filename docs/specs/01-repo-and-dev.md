# 01 — Repository, solution & dev tooling

## 1. Goal & scope

Create the repository skeleton every other spec builds in: folder layout, .NET solution and project files, shared build settings, the SvelteKit app shell, test projects, code style, the one-command dev start script, and a CI skeleton.

**In scope:** git init, folder layout, `otomo.slnx`, all empty projects with correct references, `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `.editorconfig`, `.gitignore`, web project scaffold, `scripts/dev.sh` + `scripts/dev.ps1`, `scripts/ef.sh`, the OpenAPI → TypeScript generation pipeline, a minimal CI workflow.

**Out of scope:** any feature code. Staging and release pipelines are in spec 22. The MAUI projects are created in spec 21 (this spec only reserves their folders).

## 2. Depends on

Nothing. This is the first spec to implement.

## 3. Concepts

The layout and project dependency rules are defined in [00-architecture §3](00-architecture.md#3-solution-layout-and-project-dependencies). This spec turns them into files.

## 4. Data model

None.

## 5. Contracts

### 5.1 Repository layout

```
.github/workflows/ci.yml
.editorconfig
.gitignore
.gitattributes
global.json
Directory.Build.props
Directory.Packages.props
otomo.slnx
AGENTS.md
readme.md
docs/
scripts/
  dev.sh
  dev.ps1
  ef.sh
  gen-api.sh
docker-compose.dev.yml          # optional Postgres for local dev
src/                            # projects from spec 00 §3
web/                            # SvelteKit app
sandbox/images/base/            # Dockerfile placeholders (spec 09 fills them)
sandbox/images/full/
sandbox/skills/                 # built-in skills (spec 12, 14)
tests/
  Otomo.Core.Tests/
  Otomo.Durable.Tests/
  Otomo.Persistence.Tests/
  Otomo.Runtime.Tests/
  Otomo.Sandbox.Tests/
  Otomo.Server.Tests/           # API integration tests (WebApplicationFactory)
  Otomo.TestKit/                # shared fakes: FakeChatClient, FakeSandboxProvider, builders
```

### 5.2 Build settings

`global.json`: pins the .NET 11 SDK feature band (`"rollForward": "latestFeature"`).

`Directory.Build.props` (applies to all projects):

```xml
<Project>
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <LangVersion>latest</LangVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <AnalysisLevel>latest-recommended</AnalysisLevel>
    <EnforceCodeStyleInBuild>true</EnforceCodeStyleInBuild>
    <GenerateDocumentationFile>true</GenerateDocumentationFile>     <!-- needed for IDE0005 on build; CS1591 suppressed -->
    <InvariantGlobalization>false</InvariantGlobalization>
    <Version>0.1.0</Version>
  </PropertyGroup>
</Project>
```

MAUI projects override `TargetFramework(s)`.

`Directory.Packages.props` enables central package management. Initial packages (use the latest stable version available when implementing; pin exact versions):

| Area | Packages |
|---|---|
| AI | `Microsoft.Extensions.AI`, `Microsoft.Extensions.AI.Abstractions`, `Microsoft.Extensions.AI.OpenAI`, `Anthropic` (official SDK) |
| Data | `Microsoft.EntityFrameworkCore.Sqlite`, `Npgsql.EntityFrameworkCore.PostgreSQL`, `EFCore.NamingConventions`, `Microsoft.EntityFrameworkCore.Design` |
| Web | `Microsoft.AspNetCore.OpenApi`, `Microsoft.Extensions.ApiDescription.Server`, `Scalar.AspNetCore`, `Microsoft.AspNetCore.Identity.EntityFrameworkCore` |
| Knowledge | `LiteGraph`, `XbergIo.Xberg` |
| MCP | `ModelContextProtocol`, `ModelContextProtocol.AspNetCore` |
| Sandbox | `Docker.DotNet` |
| Jobs | `Cronos` |
| Runtime | `JsonSchema.Net` (tool argument validation), `Microsoft.ML.Tokenizers` (token estimates) |
| Observability | `Serilog.AspNetCore`, `OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Exporter.OpenTelemetryProtocol`, `OpenTelemetry.Instrumentation.AspNetCore`, `OpenTelemetry.Instrumentation.Http` |
| Tests | `xunit.v3` (on Microsoft.Testing.Platform: `global.json` sets `"test": { "runner": "Microsoft.Testing.Platform" }`, so no VSTest packages), `Shouldly`, `NSubstitute`, `Testcontainers.PostgreSql`, `Microsoft.AspNetCore.Mvc.Testing`, `Microsoft.Extensions.TimeProvider.Testing` |

### 5.3 Web project

```
web/
  package.json            # npm, "type": "module"
  vite.config.ts          # SvelteKit 3: kit options (adapter-static, fallback 'index.html'), dev proxy, vitest config
  tsconfig.json           # strict
  src/
    app.html
    app.css               # Tailwind v4 entry
    routes/+layout.ts     # export const ssr = false; export const prerender = false;
    routes/+layout.svelte
    routes/+page.svelte   # placeholder "otomo"
    lib/api/openapi.json  # generated, committed
    lib/api/schema.d.ts   # generated, committed
    lib/api/client.ts     # openapi-fetch client with base URL + auth
  tests/e2e/              # Playwright
```

SvelteKit 3 notes: there is no `svelte.config.js`; kit options go into `sveltekit({...})` in `vite.config.ts`. The library alias is `#lib` (Node subpath imports in `package.json`) and imports must include the file extension (`import { api } from '#lib/api/client.ts'`). Prettier formats the web project (tabs, single quotes). `openapi-typescript` needs `"overrides": { "openapi-typescript": { "typescript": "$typescript" } }` because it declares a TypeScript 5 peer.

Scripts in `package.json`: `dev`, `build`, `preview`, `check` (`svelte-check`), `lint` (`eslint`), `format` (`prettier`), `test` (`vitest run`), `test:e2e` (`playwright test`), `gen:api` (`openapi-typescript src/lib/api/openapi.json -o src/lib/api/schema.d.ts`).

Vite dev proxy (`vite.config.ts`):

```ts
server: {
  port: 5173,
  proxy: {
    '/api':  { target: 'http://127.0.0.1:5280', changeOrigin: false },
    '/hubs': { target: 'http://127.0.0.1:5280', ws: true },
    '/ws':   { target: 'http://127.0.0.1:5280', ws: true },
    '/mcp':  { target: 'http://127.0.0.1:5280' }
  }
}
```

### 5.4 OpenAPI → TypeScript pipeline

- `Otomo.Server.Host.csproj` sets `<OpenApiGenerateDocuments>true</OpenApiGenerateDocuments>` and `<OpenApiDocumentsDirectory>$(MSBuildThisFileDirectory)../../web/src/lib/api</OpenApiDocumentsDirectory>` so `dotnet build` writes `openapi.json`.
- `scripts/gen-api.sh`: `dotnet build src/Otomo.Server.Host` then `npm --prefix web run gen:api`.
- CI runs `gen-api.sh` and fails if `git diff --exit-code web/src/lib/api` shows changes.

### 5.5 `scripts/dev.sh`

Usage: `./scripts/dev.sh [--no-web] [--no-server] [--postgres] [--reset] [--rebuild-sandbox]`

Behavior, in order:
1. `set -euo pipefail`; resolve the repo root from the script location.
2. **Check prerequisites** and print a table of what was found:
   - `dotnet --version` matches `global.json` → else exit 1 with an install hint.
   - Node.js ≥ 22 → else exit 1.
   - `npm` (ships with Node.js) → else exit 1.
   - Docker: `docker info` succeeds → else **warn** "sandboxes disabled" and export `OTOMO__SANDBOX__PROVIDER=None`.
3. `npm --prefix web install` when `web/node_modules` is missing or `package-lock.json` is newer than `web/node_modules/.package-lock.json`.
4. If Docker is available and the image `otomo-sandbox-full:dev` is missing (or `--rebuild-sandbox`), build `otomo-sandbox-base:dev` from `sandbox/images/base`, then `otomo-sandbox-full:dev` from `sandbox/images/full` (which starts `FROM otomo-sandbox-base:dev` via a build argument), and export `OTOMO__SANDBOX__BASEIMAGE=otomo-sandbox-full:dev`. Skip silently if the Dockerfiles do not exist yet.
5. If `--postgres`: `docker compose -f docker-compose.dev.yml up -d postgres`, wait for readiness, export `OTOMO__DATABASE__PROVIDER=Postgres` and the connection string.
6. If `--reset`: confirm interactively, then delete `./.data`.
7. Export `ASPNETCORE_ENVIRONMENT=Development`, `OTOMO__DATADIR=$ROOT/.data`, `OTOMO__URLS=http://127.0.0.1:5280`.
8. Start `dotnet watch --project src/Otomo.Server.Host --no-hot-reload` and `npm --prefix web run dev` in the background. Prefix each output line with a colored `[server]` / `[web]` tag.
9. `trap` `INT`/`TERM`/`EXIT` to kill both process groups.
10. When both are up, print: `UI: http://localhost:5173  API: http://127.0.0.1:5280  API docs: http://127.0.0.1:5280/api/docs`.
11. Exit when either child exits, with its exit code.

`scripts/dev.ps1` implements the same behavior for Windows PowerShell 7.

### 5.6 `scripts/ef.sh`

`./scripts/ef.sh add <Name>` adds a migration named `<Name>` to both `Otomo.Persistence.Sqlite` and `Otomo.Persistence.Postgres`. `./scripts/ef.sh check` runs `has-pending-model-changes` for both. Other arguments pass through to `dotnet ef`.

## 6. Behavior

- The server listens on `5280` in development; the SPA dev server on `5173`. In production the server serves the built SPA itself (spec 03 §6, item 7).
- `.data/` (dev data dir) and `web/build/` are git-ignored.

## 7. UI

Only a placeholder page that calls `GET /api/meta` and shows the server version — proves the proxy and generated client work.

## 8. Configuration & security

- `.gitignore` must cover `.data/`, `bin/`, `obj/`, `node_modules/`, `web/build/`, `.svelte-kit/`, `*.user`, `.env*`, `appsettings.*.local.json`.
- `appsettings.Development.json` contains no secrets. Local overrides go in `appsettings.Development.local.json` (git-ignored, loaded if present).

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| ✅ RD-01 | `git init`, `.gitignore`, `.gitattributes` (LF for `*.sh`), `.editorconfig` (C# conventions: file-scoped namespaces, `var` when obvious, 4 spaces; web: 2 spaces) | `git status` clean after commit; shell scripts have LF endings |
| ✅ RD-02 | `global.json`, `Directory.Build.props`, `Directory.Packages.props` with packages from §5.2 | `dotnet restore` succeeds |
| ✅ RD-03 | Create all `src/` and `tests/` projects from spec 00 §3 (except MAUI) with the allowed references only; `otomo.slnx` | `dotnet build otomo.slnx` passes with zero warnings; a test asserts the reference rules (e.g. via `NetArchTest` or by reading project files) |
| ✅ RD-04 | `Otomo.Server.Host` minimal `Program.cs` with `GET /api/meta` returning `{ serverVersion }`, OpenAPI build-time generation into `web/src/lib/api` | `dotnet build` writes `openapi.json`; `curl :5280/api/meta` returns JSON |
| ✅ RD-05 | Scaffold `web/` (SvelteKit SPA, Tailwind v4, bits-ui, eslint, prettier, vitest, Playwright), `gen:api`, `client.ts`, placeholder page calling `/api/meta` | `npm run check`, `npm run lint`, `npm test`, `npm run build` all pass; dev page shows the version through the proxy |
| RD-06 ✅ (`dev.ps1` and `--postgres` not yet run: no PowerShell or Docker on the dev machine) | `scripts/dev.sh` and `scripts/dev.ps1` per §5.5, `docker-compose.dev.yml` with `pgvector/pgvector:pg17` | One command starts both; Ctrl+C stops both; missing Docker only warns; `--postgres` works |
| ✅ RD-07 | `scripts/ef.sh`, `scripts/gen-api.sh` | Commands work as described in §5.4 and §5.6 |
| ✅ RD-08 | `Otomo.TestKit` project with `FakeTimeProvider` helpers and empty placeholders for `FakeChatClient` / `FakeSandboxProvider` (filled by later specs) | Referenced by all test projects |
| RD-09 ✅ | `.github/workflows/ci.yml`: on PR and push — .NET restore/build/test, web install/check/lint/test/build, OpenAPI drift check, migration check (once spec 02 adds migrations) | Workflow passes on a clean checkout |

## 10. Tests

- Architecture test for project references (RD-03).
- CI itself is the integration test for the tooling.
- Manually verify `dev.sh` on Linux and macOS, `dev.ps1` on Windows.

## 11. Open questions / later

- License for the repository (MIT, Apache-2.0, AGPL, or private) — the owner decides before the first public push.
- Renovate or Dependabot for dependency updates.
