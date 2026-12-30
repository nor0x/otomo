<h1 align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="avatomo/brand/otomo-logo-reversed.svg">
    <img src="avatomo/brand/otomo-logo-ink.svg" alt="otomo" width="320">
  </picture>
</h1>

**A self-hosted workspace for many AI agents.** Each agent gets its own computer, knowledge, skills, tools and way of working. You see them all in one place: chat with them, answer their questions, approve their actions, schedule their work, and collect what they produce. It runs on a VPS, in the cloud, or as a desktop app, and you can reach it from your phone.

![The otomo room: Mira waits for approval to deploy v2.14 to production and Juno asks how to answer a refund request; Rhea reads the latency dashboard and Theo researches competitor pricing; Kai and Nora are around; below, the board with upcoming jobs, the release notes and the weekly signups chart](docs/images/room.png)

## What each agent has

| | |
|---|---|
| **Sandbox** | Its own container with a persistent home: shell, files, ports, terminal. Built from reusable templates (base image, setup scripts, env vars, secrets, repos) — e.g. "PowerShell preinstalled". |
| **Knowledge** | Knowledge bases with vector search and GraphRAG (LiteGraph), with documents extracted by xberg from 100+ formats. |
| **Skills** | Reusable know-how in the open Agent Skills format, loaded on demand. |
| **MCP servers** | Tools from any MCP server — stdio inside the sandbox or remote over HTTP with OAuth. |
| **Instructions** | Markdown instructions with variables, versioned with the rest of the configuration. |
| **Output type** | What it must deliver: markdown, a code project from a template, a chart, HTML, PDF, Word, Excel, PowerPoint, structured JSON, an interactive UI, or your own format — validated before the run ends. |
| **Interactive UI** | Optionally answers with cards, tables, charts, forms and buttons that otomo draws in the chat, in questions and as artifacts, written in [OpenUI Lang](https://github.com/thesysdev/openui) ([guide](docs/guides/generative-ui.md)). |
| **Browser** | Headless or headful Chromium in its sandbox, with a live view where you can watch and take over. |
| **Human in the loop** | It can ask you questions, offer options or forms, and request approval before risky actions. Runs can wait for days. |
| **Session secrets** | It can ask you for a token or password in a password card, then use it in its commands or `web_fetch` headers without ever seeing it. Keep one for the agent, or give it permanent secret variables in its settings ([guide](docs/guides/session-secrets.md)). |
| **Jobs** | Cron schedules, webhooks and manual runs with parameters. |
| **Threads** | Many conversations per agent, with full history. |
| **Durable execution** | Every run, tool call and wait survives crashes and restarts, without repeating side effects. |
| **Logs & traces** | Structured logs, run traces, token and cost tracking, OpenTelemetry export. |
| **Model** | OpenAI, Anthropic, OpenRouter, or local models (Ollama, LM Studio, any OpenAI-compatible server), with fallbacks. |
| **Subscriptions** | Optionally runs the official Claude Code or Codex CLI inside its sandbox, so you can use your own subscription (see the terms notice in [spec 08](docs/specs/08-external-harness.md)). |

## The workspace

- Agents first: every agent has a living avatar face that shows what it is doing. The room on the home page groups them by what they need from you (needs you, working, around, resting), and each agent has a profile with what it is good at, what it made and who it works with.
- A chat with streaming markdown, attachments, slash commands, tool cards, approval and question cards, and a terminal fallback. `@mention` other agents to bring them into the conversation: each answers in the same thread, and you approve their actions right there.
- Voice input: talk instead of typing with the microphone button next to Send, transcribed by Whisper on your own server or by a provider such as OpenAI ([guide](docs/guides/voice-input.md)).
- An artifact panel and a library for everything agents produce, plus knowledge and skills.
- Agents can check on and delegate to other agents, and — if you allow it — customize the workspace itself (create agents, jobs, skills, dashboard widgets), always with your approval.
- A customizable board of widgets below the room, an inbox, custom slash commands, themes, passkeys, backups, and settings for everything.
- Home designs: pick another look for the home page (Mission control, Kanban, Terminal, Synthwave, Pixel party, the isometric Realm, the hand-drawn Doodle) or build your own from templates and sandboxed script blocks, and share them as packs ([guide](docs/guides/home-designs.md)).
- Updates: the server tells you when a new release is out (it never updates itself), and the desktop app updates itself.

## Get started

### Quick start on a VPS

A fresh Ubuntu 24.04 or Debian 13 VM with 2 CPUs, 4 GB of memory and 30 GB of disk, reachable over SSH. otomo gets the host's Docker socket to start sandboxes, which is root-equivalent on that host, so give it a VM of its own ([security model](docs/security.md)).

On the VPS, as a user with `sudo`:

```bash
curl -fsSL https://raw.githubusercontent.com/nor0x/otomo/main/scripts/install.sh | bash
```

The [install script](scripts/install.sh) installs Docker if it is missing (it asks first), puts the compose file and a private `.env` into `~/otomo`, pulls the latest release (or builds the images from source while there is none), starts otomo on `127.0.0.1:8080`, waits until it is healthy and prints the setup token. Options go after `bash -s --`: `--postgres` for PostgreSQL instead of SQLite, `--version <x.y.z>`, `--edge` for the image built from `main`, `--port`, `--dir`; `--help` lists them. Run it again to update; it keeps your `.env`.

otomo listens on `127.0.0.1` only. From your own computer, open a tunnel:

```bash
ssh -L 8080:127.0.0.1:8080 <user>@<your-vps>
```

Open <http://localhost:8080>, enter the setup token, create your account, add a model provider in **Settings → Model providers**, and create your first agent. For a permanent address with HTTPS, put [Tailscale](docs/guides/deploy-tailscale.md) or [Caddy](docs/guides/deploy-caddy.md) in front of it. The same steps by hand, updates and uninstalling are in [deploy-compose.md](docs/guides/deploy-compose.md).

### Other ways to run it

| | |
|---|---|
| [Docker Compose on a VPS](docs/guides/deploy-compose.md) | The quick start above, step by step by hand |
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
4. For Docker Compose, read scripts/install.sh and use it (it follows deploy-compose.md and asks before it installs
   Docker); pass --postgres if I want PostgreSQL. It pins the latest release from
   https://github.com/nor0x/otomo/releases, or builds the images from source while there is none.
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

### CI/CD

| | |
|---|---|
| [![CI](https://github.com/nor0x/otomo/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/nor0x/otomo/actions/workflows/ci.yml?query=branch%3Amain) | Format, build and test on Linux, Windows and macOS; web checks; API and migration checks; end-to-end tests; native app builds; secret scan |
| [![Sandbox images](https://github.com/nor0x/otomo/actions/workflows/images.yml/badge.svg?branch=main)](https://github.com/nor0x/otomo/actions/workflows/images.yml?query=branch%3Amain) | Builds and smoke-tests the sandbox images, publishes `edge` |
| [![Staging](https://github.com/nor0x/otomo/actions/workflows/staging.yml/badge.svg?branch=main)](https://github.com/nor0x/otomo/actions/workflows/staging.yml?query=branch%3Amain) | Builds the server image `edge` and deploys it to staging after CI passes on `main` |
| [![Release](https://github.com/nor0x/otomo/actions/workflows/release.yml/badge.svg?event=push)](https://github.com/nor0x/otomo/actions/workflows/release.yml) | On a `v*` tag: images, server binaries, app packages, SBOMs and the GitHub Release |
| [![Pages](https://github.com/nor0x/otomo/actions/workflows/pages.yml/badge.svg?branch=main)](https://github.com/nor0x/otomo/actions/workflows/pages.yml?query=branch%3Amain) | Publishes the landing page |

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
| [`docs/guides/session-secrets.md`](docs/guides/session-secrets.md) | Session secrets and agent secret variables: giving an agent a token it can use but not see, keeping it for the agent, and the sandbox caveat |
| [`docs/guides/browser.md`](docs/guides/browser.md) | The agent's browser, the live view and logging in for an agent |
| [`docs/guides/home-designs.md`](docs/guides/home-designs.md) | Home designs: themes, templates, script blocks, packs and galleries |
| [`docs/guides/voice-input.md`](docs/guides/voice-input.md) | Voice input: local or hosted transcription, models, HTTPS for the microphone, privacy |
| [`docs/guides/generative-ui.md`](docs/guides/generative-ui.md) | Interactive UI from agents: where it shows, turning it on, artifacts, security and the component reference |
| [`docs/guides/native-testing.md`](docs/guides/native-testing.md) | Testing the native apps |
| [`docs/guides/release-checklist.md`](docs/guides/release-checklist.md) | Security checklist before every release |
| [`docs/notes/original-ideas.md`](docs/notes/original-ideas.md) | The original idea list |
| [`avatomo/readme.md`](avatomo/readme.md) | avatomo, the avatar library behind every agent's face, its playground and the logo explorations |
