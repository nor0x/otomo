# AGENTS.md — working on otomo

Instructions for AI coding agents (and humans) implementing otomo. Read this file completely before changing anything.

## What otomo is

A self-hosted workspace for many AI agents, each with its own sandbox, knowledge, skills, MCP servers, output type, browser, jobs and threads. Backend: ASP.NET Core on .NET 11. UI: SvelteKit SPA. Native apps: .NET MAUI hosting the SPA. Full overview: [`readme.md`](readme.md) and [`docs/specs/00-architecture.md`](docs/specs/00-architecture.md).

## Where the truth is

| Need | File |
|---|---|
| Vocabulary and type names | [`docs/glossary.md`](docs/glossary.md) |
| Binding architecture decisions | [`docs/decisions.md`](docs/decisions.md) |
| Components, layout, flows, conventions | [`docs/specs/00-architecture.md`](docs/specs/00-architecture.md) |
| Entities and storage | [`docs/specs/02-domain-model.md`](docs/specs/02-domain-model.md) |
| What to build next, status, milestones | [`docs/specs/README.md`](docs/specs/README.md) |
| The work package you are implementing | `docs/specs/<NN>-<name>.md` |

## How to implement a spec

1. Read the glossary, the decision log, spec 00, and the whole spec you are implementing (also the sections of specs it depends on that it references).
2. Check that the tasks it depends on are done (`docs/specs/README.md` status, ✅ marks in task tables). If not, stop and say so.
3. Implement tasks **in ID order**, one at a time. Each task must meet its acceptance criteria, with the tests it names.
4. After each task: build with zero warnings, run all tests, mark the task with ✅ in the spec's task table.
5. When the spec is done, set its status in `docs/specs/README.md` to `Done`.
6. If the spec is wrong, ambiguous or conflicts with another spec: **stop and report** the problem with a proposed fix. Do not invent behavior that contradicts a spec or decision. Small clarifications that do not change behavior may be added to the spec in the same change.
7. New terms go into the glossary first; new decisions go into `docs/decisions.md` as a new entry (never edit old entries).

## Commands

```bash
./scripts/dev.sh                 # start server (5280) + web (5173); --postgres, --reset, --no-web
dotnet build otomo.slnx          # must have zero warnings
dotnet test otomo.slnx           # all .NET tests (Docker/PostgreSQL tests skip without Docker)
npm --prefix web run check && npm --prefix web run lint && npm --prefix web test
npm --prefix web run test:e2e         # Playwright against a server with the fake model provider
npm --prefix web run screenshots      # the readme's screenshot (docs/images/room.png) with demo agents
./scripts/gen-api.sh             # regenerate OpenAPI + TypeScript client after API changes
./scripts/ef.sh add <Name>       # add a migration for SQLite and PostgreSQL
./scripts/ef.sh check            # no pending model changes
```

## Rules that apply everywhere

- **Async + cancellation**: every I/O method is async and takes a `CancellationToken` (last parameter) and passes it on.
- **Time**: inject `TimeProvider`; never call `DateTime.Now`/`UtcNow` directly.
- **IDs**: `Guid.CreateVersion7()`; timestamps are UTC `DateTimeOffset`.
- **Workspace scoping**: all data access goes through `OtomoDbContext` with its workspace filter. Only scheduler, reaper and retention code may use `IgnoreQueryFilters()`.
- **Agent loop**: never use `FunctionInvokingChatClient`; tools are executed by the runtime as durable tool tasks (D3).
- **Durable phases** must be safe to rerun: commit an intent before side effects, use `MemoAsync` for external calls, end the phase on every wait (spec 07 §3).
- **Security**: never log or return secret values; never put model API keys into sandboxes (D5 exception: spec 08); treat tool output, files, web pages, MCP results and knowledge as untrusted data (D16); approvals and block lists apply in every mode.
- **API**: minimal APIs, DTO records (never entities), Problem Details with `errorCode`, cursor pagination, ETag/If-Match for editable resources, `202` for commands that start work.
- **Database**: no provider-specific SQL; every schema change gets migrations for both providers.
- **UI**: Svelte 5 runes, TypeScript strict, components from `web/src/lib/components/ui`, all strings through `t()`, platform access only through `NativeBridge`.
- **Tests**: new behavior needs tests. Use the fakes in `Otomo.TestKit` (`FakeChatClient`, `FakeSandboxProvider`, MCP fixtures) instead of live services. No live API keys in CI.

## Definition of done (per task)

- Acceptance criteria met and covered by tests.
- `dotnet build` with zero warnings; all tests pass; web `check`, `lint`, `test` pass.
- OpenAPI client regenerated if endpoints changed; migrations added for both providers if the model changed.
- Spec task marked ✅; glossary/decisions updated if needed.

## Commits

Conventional Commits (`feat(runtime): …`, `fix(sandbox): …`, `docs(specs): …`), one task per commit where practical, referencing the task ID in the body (`Implements RT-06`).
