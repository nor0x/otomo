<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="avatomo/brand/otomo-logo-reversed.svg">
    <img src="avatomo/brand/otomo-logo-ink.svg" alt="otomo" width="320">
  </picture>
</h1>

**A self-hosted workspace for many AI agents.** Each agent gets its own computer, knowledge, skills, tools and way of working. You see them all in one place: chat with them, answer their questions, approve their actions, schedule their work, and collect what they produce. It runs on a VPS, in the cloud, or as a desktop app, and you can reach it from your phone.

![The otomo room: Mira waits for approval to deploy, Juno asks how to answer a refund request, Theo and Rhea are working, Kai and Nora are around; below, the board with upcoming jobs and a pinned chart](docs/images/room.png)

> **Status: pre-release.** The server, the web UI and every agent feature (milestones M0–M8 and M10) are built and tested. Milestone M9 is in progress: the native apps (the Linux desktop app works and updates itself; Windows, macOS, iOS and Android are not verified on real devices yet) and the release pipeline. There is no tagged release and no published image yet, so for now you build otomo from source; the [quick start](#quick-start-on-a-vps) shows how. Progress per spec: [`docs/specs/README.md`](docs/specs/README.md).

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
- An artifact panel and a library for everything agents produce, plus knowledge and skills.
- Agents can check on and delegate to other agents, and — if you allow it — customize the workspace itself (create agents, jobs, skills, dashboard widgets), always with your approval.
- A customizable board of widgets below the room, an inbox, custom slash commands, themes, passkeys, backups, and settings for everything.
- Updates: the server tells you when a new release is out (it never updates itself), and the desktop app updates itself.

## Get started

### Quick start on a VPS

A fresh Ubuntu 24.04 or Debian 13 VM with 2 CPUs, 4 GB of memory and 30 GB of disk, reachable over SSH. otomo gets the host's Docker socket to start sandboxes, which is root-equivalent on that host, so give it a VM of its own ([security model](docs/security.md)).

On the VPS, install Docker and let your user run it (log out and back in afterwards):

```bash
curl -fsSL https://get.docker.com | sh && sudo usermod -aG docker $USER
```

Get the code and build the server image and the sandbox images (until the first release is published; this takes a while, the sandbox image is about 4.3 GB):

```bash
git clone https://github.com/nor0x/otomo.git && cd otomo
```
```bash
docker build -t otomo-server:dev . && docker buildx bake -f sandbox/images/docker-bake.hcl --load
```

Configure and start it:

```bash
cd deploy && cp .env.example .env && chmod 600 .env
```
```bash
sed -i -e "s/^DOCKER_GID=.*/DOCKER_GID=$(stat -c %g /var/run/docker.sock)/" -e "s|^OTOMO_IMAGE=.*|OTOMO_IMAGE=otomo-server:dev|" .env
```
```bash
docker compose up -d && sleep 30 && docker compose logs otomo | grep "setup token"
```

otomo listens on `127.0.0.1:8080` only. From your own computer, open a tunnel:

```bash
ssh -L 8080:127.0.0.1:8080 <user>@<your-vps>
```

Open <http://localhost:8080>, enter the setup token, create your account, add a model provider in **Settings → Model providers**, and create your first agent. For a permanent address with HTTPS, put [Tailscale](docs/guides/deploy-tailscale.md) or [Caddy](docs/guides/deploy-caddy.md) in front of it; the full walkthrough, updates and uninstalling are in [deploy-compose.md](docs/guides/deploy-compose.md).

### Other ways to run it

| | |
|---|---|
| [Docker Compose on a VPS](docs/guides/deploy-compose.md) | The full guide for the quick start above, with release images once they are published |
| [Bare metal with systemd](docs/guides/deploy-bare-metal.md) | The self-contained `otomo-server` as a service, without Compose |
| [Desktop app](docs/guides/deploy-desktop.md) | otomo on your own computer, with its own local server ([installing the apps](docs/guides/installing-apps.md)) |
| [PostgreSQL](docs/guides/deploy-postgres.md) | Instead of the default SQLite |
| [Tailscale](docs/guides/deploy-tailscale.md) · [Caddy](docs/guides/deploy-caddy.md) | HTTPS access and pairing phones |
| [Backups](docs/guides/backup-restore.md) | Backups and restore for every install |

### Let a coding agent set it up

Paste this prompt into a coding agent (Claude Code, Codex, …) running on the machine where otomo should run, or on a computer that can SSH into it:

```text
Help me install otomo, a self-hosted workspace for AI agents: https://github.com/nor0x/otomo

1. Ask me first:
   - where it should run: a Linux VPS or server with Docker Compose (recommended), a Linux server with
     systemd and no Compose, or the desktop app on this computer;
   - how I will reach it: an SSH tunnel only, Tailscale, or my own domain with HTTPS through Caddy;
   - whether I want PostgreSQL instead of the default SQLite.
2. Get the repository and read, before you run anything: readme.md, docs/security.md, and the guide for my
   choice in docs/guides/ (deploy-compose.md, deploy-bare-metal.md or deploy-desktop.md, plus
   deploy-tailscale.md, deploy-caddy.md or deploy-postgres.md as needed). Follow the guide; where this prompt
   and the guide disagree, the guide wins.
3. Check the machine: OS and architecture, CPUs, memory and free disk (at least 2 CPUs, 4 GB, 30 GB), Docker
   Engine with the compose plugin, and whether my user can run docker. Tell me what is missing and ask before
   you install system packages or change system settings.
4. Look at https://github.com/nor0x/otomo/releases. If there is no release yet, build the images from the
   checkout as the readme's "Quick start on a VPS" shows; otherwise use the release images and pin the version.
5. Safety:
   - otomo gets the Docker socket, which is root-equivalent. Tell me if this machine runs other services and
     recommend a dedicated VM.
   - Keep otomo on 127.0.0.1. Never publish port 8080 on a public interface, and ask me before you open any
     firewall port or change DNS.
   - Keep .env at mode 0600, never commit it, and never print secrets in full.
   - Do not ask me for model API keys: I add those in the web UI after setup.
6. Start otomo and check it: the container is healthy and `curl -fsS http://127.0.0.1:8080/health/ready`
   prints Healthy. Find the setup token in the logs.
7. Finish with a short summary: the address to open (or the exact ssh -L command), where the setup token is,
   how to update, how to make backups (docs/guides/backup-restore.md), and anything you skipped or that failed.
```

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

.NET 11 · ASP.NET Core · EF Core (SQLite / PostgreSQL) · Microsoft.Extensions.AI · official MCP C# SDK · LiteGraph · xberg · Docker · SvelteKit (Svelte 5, TypeScript, Vite, Tailwind) · .NET MAUI with the maui-labs AppKit and GTK4 backends · Velopack · GitHub Actions.

## Development

Prerequisites: the .NET 11 SDK (version in [`global.json`](global.json)), Node.js 22+ with npm, and Docker for sandboxes (without Docker, otomo runs with sandboxes turned off).

```bash
./scripts/dev.sh
```

starts the server (`http://127.0.0.1:5280`, API docs at `/api/docs`) and the web UI with hot reload (`http://localhost:5173`), and builds the sandbox images on the first run. Options: `--postgres`, `--reset`, `--no-web`, `--rebuild-sandbox`; on Windows use `scripts/dev.ps1`.

Before you change code, read [`AGENTS.md`](AGENTS.md): how specs are implemented, the commands for builds, tests, migrations and the API client, and the rules that apply everywhere.

## Documentation

| | |
|---|---|
| [`AGENTS.md`](AGENTS.md) | How to work on the code (for AI coding agents and humans) |
| [`docs/specs/README.md`](docs/specs/README.md) | Spec index, milestones, status, dependency graph, traceability |
| [`docs/glossary.md`](docs/glossary.md) | Vocabulary |
| [`docs/decisions.md`](docs/decisions.md) | Architecture decisions |
| [`docs/security.md`](docs/security.md) | Security model: assets, actors, threats and mitigations, HTTP security headers |
| [`deploy/README.md`](deploy/README.md) | The Docker Compose files and the acceptance checklist for a fresh VPS |
| [`docs/guides/deploy-compose.md`](docs/guides/deploy-compose.md) | Deployment: a VPS with Docker Compose |
| [`docs/guides/deploy-bare-metal.md`](docs/guides/deploy-bare-metal.md) | Deployment: bare metal with systemd (`otomo-server install-service`) |
| [`docs/guides/deploy-tailscale.md`](docs/guides/deploy-tailscale.md) | Reaching otomo through Tailscale, pairing phones |
| [`docs/guides/deploy-caddy.md`](docs/guides/deploy-caddy.md) | otomo behind Caddy with automatic HTTPS |
| [`docs/guides/deploy-desktop.md`](docs/guides/deploy-desktop.md) | The desktop app: sandbox engines, keeping the server running, other devices |
| [`docs/guides/deploy-postgres.md`](docs/guides/deploy-postgres.md) | otomo with PostgreSQL |
| [`docs/guides/backup-restore.md`](docs/guides/backup-restore.md) · [`backup-format.md`](docs/guides/backup-format.md) | Backups and restore for every install; the backup format |
| [`docs/guides/installing-apps.md`](docs/guides/installing-apps.md) | Installing the desktop and mobile app packages, and what unsigned packages show |
| [`docs/guides/sandbox-templates.md`](docs/guides/sandbox-templates.md) | Sandbox templates and the sandbox security model |
| [`docs/guides/browser.md`](docs/guides/browser.md) | The agent's browser, the live view and logging in for an agent |
| [`docs/guides/home-designs.md`](docs/guides/home-designs.md) | Home designs: themes, templates, script blocks, packs and galleries |
| [`docs/guides/native-testing.md`](docs/guides/native-testing.md) | Testing the native apps |
| [`docs/guides/release-checklist.md`](docs/guides/release-checklist.md) | Security checklist before every release |
| [`docs/notes/original-ideas.md`](docs/notes/original-ideas.md) | The original idea list |
| [`avatomo/readme.md`](avatomo/readme.md) | avatomo, the avatar library behind every agent's face, its playground and the logo explorations |

## Inspiration

- [Rakazo](https://github.com/elie222/rakazo) — agents with their own computers, memory and routines; runtime vs. computer separation.
- [AgentsInTheCloud](https://github.com/lucasmeijer/AgentsInTheCloud) — container-per-workspace sandboxes with an in-container gateway; official CLIs as agent types.
- [pi durable](https://github.com/earendil-works/pi/tree/main/packages/durable) — durable execution model for agent runs.
- [LiteGraph](https://github.com/litegraphdb/litegraph) and [xberg](https://github.com/xberg-io/xberg) — knowledge storage and document extraction.
- [maui-labs](https://github.com/dotnet/maui-labs) — macOS AppKit and Linux GTK4 backends for .NET MAUI.
