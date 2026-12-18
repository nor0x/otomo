# otomo

**A self-hosted workspace for many AI agents.** Each agent gets its own computer, knowledge, skills, tools and way of working. You see them all in one place: chat with them, answer their questions, approve their actions, schedule their work, and collect what they produce. It runs on a VPS, in the cloud, or as a desktop app, and you can reach it from your phone.

> **Status:** specification phase. There is no code yet. The specs in [`docs/specs/`](docs/specs/README.md) are written as work packages for AI coding agents. Start with [`AGENTS.md`](AGENTS.md).

## What each agent has

| | |
|---|---|
| **Sandbox** | Its own container with a persistent home: shell, files, ports, terminal. Built from reusable templates (base image, setup scripts, env vars, secrets, repos) — e.g. "PowerShell preinstalled". |
| **Knowledge** | Knowledge bases with vector search and GraphRAG (LiteGraph), with documents extracted by xberg from 100+ formats. |
| **Skills** | Reusable know-how in the open Agent Skills format, loaded on demand. |
| **MCP servers** | Tools from any MCP server — stdio inside the sandbox or remote over HTTP with OAuth. |
| **Instructions** | Markdown instructions with variables, versioned with the rest of the configuration. |
| **Output type** | What it must deliver: markdown, a code project from a template, a chart, HTML, PDF, Word, Excel, PowerPoint, structured JSON, or your own format — validated before the run ends. |
| **Browser** | Headless or headful Chromium in its sandbox, with a live view where you can watch and take over. |
| **Human in the loop** | It can ask you questions, offer options or forms, and request approval before risky actions. Runs can wait for days. |
| **Jobs** | Cron schedules, webhooks and manual runs with parameters. |
| **Threads** | Many conversations per agent, with full history. |
| **Durable execution** | Every run, tool call and wait survives crashes and restarts, without repeating side effects. |
| **Logs & traces** | Structured logs, run traces, token and cost tracking, OpenTelemetry export. |
| **Model** | OpenAI, Anthropic, OpenRouter, or local models (Ollama, LM Studio, any OpenAI-compatible server), with fallbacks. |
| **Subscriptions** | Optionally runs the official Claude Code or Codex CLI inside its sandbox, so you can use your own subscription (see the terms notice in [spec 08](docs/specs/08-external-harness.md)). |

## The workspace

- Agents first: every agent has a living avatar face that shows what it is doing. The room on the home page groups them by what they need from you (needs you, working, around, resting), and each agent has a profile with what it is good at, what it made and who it works with.
- A chat with streaming markdown, attachments, slash commands, tool cards, approval and question cards, and a terminal fallback. `@mention` other agents to bring them into the conversation: each answers in the same thread, and you approve their actions right there.
- An artifact panel and gallery for everything agents produce.
- Agents can check on and delegate to other agents, and — if you allow it — customize the workspace itself (create agents, jobs, skills, dashboard widgets), always with your approval.
- A customizable board of widgets below the room, a library of artifacts, knowledge and skills, custom slash commands, themes, and settings for everything.

## Architecture

```mermaid
flowchart LR
  UI[Browser · Desktop app · Mobile app<br/>SvelteKit SPA] -->|REST + SignalR| S[otomo-server<br/>ASP.NET Core · agent runtime · durable harness]
  S --> DB[(SQLite or PostgreSQL)]
  S --> KG[(LiteGraph<br/>vectors + graph)]
  S -->|Docker Engine API · sandboxd| SB[Agent sandboxes<br/>shell · files · browser · CLIs]
  S --> M[Model providers]
  S --> MCP[MCP servers]
```

- **One server process** hosts the API, realtime hub, agent loops and scheduler. The agent loop runs in the server; sandboxes are the computers agents act on.
- **Run it anywhere**: a Docker container on a VPS or home server, a binary with systemd, or inside the desktop app (Windows, macOS, Linux), which runs its own local server. The mobile apps (iOS, Android) connect to a server, e.g. over Tailscale, after pairing with a QR code.

Details: [architecture overview](docs/specs/00-architecture.md) · [decision log](docs/decisions.md) · [glossary](docs/glossary.md).

## Stack

.NET 11 · ASP.NET Core · EF Core (SQLite / PostgreSQL) · Microsoft.Extensions.AI · official MCP C# SDK · LiteGraph · xberg · Docker · SvelteKit (Svelte 5, TypeScript, Vite, Tailwind) · .NET MAUI with the maui-labs AppKit and GTK4 backends · GitHub Actions.

## Documentation

| | |
|---|---|
| [`AGENTS.md`](AGENTS.md) | How to work on the code (for AI coding agents and humans) |
| [`docs/specs/README.md`](docs/specs/README.md) | Spec index, milestones, dependency graph, traceability |
| [`docs/glossary.md`](docs/glossary.md) | Vocabulary |
| [`docs/decisions.md`](docs/decisions.md) | Architecture decisions |
| [`docs/notes/original-ideas.md`](docs/notes/original-ideas.md) | The original idea list |
| [`docs/security.md`](docs/security.md) | Security model: assets, actors, threats and mitigations, HTTP security headers |
| [`docs/guides/release-checklist.md`](docs/guides/release-checklist.md) | Security checklist before every release |
| [`deploy/README.md`](deploy/README.md) | Running otomo with Docker Compose |
| [`docs/guides/deploy-compose.md`](docs/guides/deploy-compose.md) | Deployment: a VPS with Docker Compose |
| [`docs/guides/deploy-bare-metal.md`](docs/guides/deploy-bare-metal.md) | Deployment: bare metal with systemd (`otomo-server install-service`) |
| [`docs/guides/deploy-tailscale.md`](docs/guides/deploy-tailscale.md) | Reaching otomo through Tailscale, pairing phones |
| [`docs/guides/deploy-caddy.md`](docs/guides/deploy-caddy.md) | otomo behind Caddy with automatic HTTPS |
| [`docs/guides/deploy-desktop.md`](docs/guides/deploy-desktop.md) | The desktop app: sandbox engines, keeping the server running, other devices |
| [`docs/guides/deploy-postgres.md`](docs/guides/deploy-postgres.md) | otomo with PostgreSQL |
| [`docs/guides/backup-restore.md`](docs/guides/backup-restore.md) | Backups and restore for every install |
| [`docs/guides/installing-apps.md`](docs/guides/installing-apps.md) | Installing the desktop and mobile app packages, and what unsigned packages show |

## Development

Once milestone M0 is implemented:

```bash
./scripts/dev.sh
```

starts the server and the web UI with hot reload (prerequisites: .NET 11 SDK, Node.js 22+ with npm; Docker for sandboxes).

## Inspiration

- [Rakazo](https://github.com/elie222/rakazo) — agents with their own computers, memory and routines; runtime vs. computer separation.
- [AgentsInTheCloud](https://github.com/lucasmeijer/AgentsInTheCloud) — container-per-workspace sandboxes with an in-container gateway; official CLIs as agent types.
- [pi durable](https://github.com/earendil-works/pi/tree/main/packages/durable) — durable execution model for agent runs.
- [LiteGraph](https://github.com/litegraphdb/litegraph) and [xberg](https://github.com/xberg-io/xberg) — knowledge storage and document extraction.
- [maui-labs](https://github.com/dotnet/maui-labs) — macOS AppKit and Linux GTK4 backends for .NET MAUI.
