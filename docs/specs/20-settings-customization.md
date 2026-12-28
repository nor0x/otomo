# 20 — Settings & customization

## 1. Goal & scope

One place to configure otomo, and a workspace the user can shape: appearance, a customizable dashboard and sidebar, custom slash commands — editable by the user and, when allowed, by agents. Plus secrets, workspace defaults, backups and configuration export.

**In scope:** the settings page structure, workspace settings, user preferences (appearance, layout, chat), the layout JSON schema and dashboard widgets, custom slash commands, secrets management, backup and restore, workspace configuration export/import, about/licenses.

**Out of scope:** settings pages whose content belongs to other specs (providers 04, MCP 13, templates 09, output types 14, notifications 15, devices 03, diagnostics 18) — this spec only places them in the settings navigation.

## 2. Depends on

- 02 (`UserPreference`, `SlashCommand`, `Secret`, `Workspace.Settings`), 03, 19.

## 3. Concepts

- **Preference**: per-user JSON document under a key (`appearance`, `layout`, `chat`).
- **Layout**: which nav items show, which agents are pinned, which widgets the overview dashboard shows. Agents with workspace control can change it through `update_layout` (spec 17), always with approval.

## 4. Data model

### 4.1 Preference documents (validated by JSON Schema files in `Otomo.Server/Preferences/Schemas/`)

```jsonc
// appearance
{ "theme": "system", "accent": "#4f46e5", "density": "comfortable", "fontSize": 15, "codeTheme": "github-dark", "chatWidth": "normal" }

// chat
{ "enterToSend": true, "showReasoning": "collapsed", "toolCards": "compact", "defaultSubmitMode": "steer", "rightPanelDefault": "artifacts" }

// layout
{
  "version": 1,
  "sidebar": {
    "items": ["overview", "inbox", "agents", "artifacts", "jobs", "knowledge", "skills", "usage"],
    "pinnedAgentIds": ["…"],
    "collapsed": false
  },
  "home": {
    "widgets": [
      { "id": "w1", "type": "agentGrid", "size": "full" },
      { "id": "w2", "type": "inbox", "size": "md" },
      { "id": "w3", "type": "runningNow", "size": "md" },
      { "id": "w4", "type": "upcomingJobs", "size": "sm" },
      { "id": "w5", "type": "usage", "size": "sm", "options": { "range": "7d" } },
      { "id": "w6", "type": "pinnedArtifacts", "size": "lg" },
      { "id": "w7", "type": "artifact", "size": "lg", "options": { "artifactId": "…" } },
      { "id": "w8", "type": "markdown", "size": "md", "options": { "content": "## Notes" } },
      { "id": "w9", "type": "quickPrompt", "size": "md", "options": { "agentId": "…", "placeholder": "Ask the researcher…" } }
    ]
  }
}
```

Widget types (v1): `agentGrid`, `inbox`, `runningNow`, `upcomingJobs`, `usage`, `pinnedArtifacts`, `artifact` (shows the latest version of one artifact — e.g. a daily report produced by a job), `markdown`, `quickPrompt` (a composer that starts a new thread on an agent), `jobStatus` (last runs of one job). Sizes: `sm` (1/4), `md` (1/2), `lg` (3/4), `full`; on mobile every widget is full width.

Spec 23 §4.5 moves `layout` to version 2: `sidebar` becomes `rail` (pinned agents, shortcuts, expanded) plus `room` options, the server upgrades version 1 documents, and `agentGrid` is retired (the room replaces it; the board of widgets sits below the room). `appearance` gains `avatarMotion`. Spec 26 §6.7 adds `appearance.appTheme` (a home theme applied to the whole app, or null). `accent` also takes a custom color `#rrggbb` (lower case) besides the named presets, and `appearance` gains `avatarLook` and `avatarOutline` (spec 23 §6.3).

### 4.2 Workspace settings
`Workspace.Settings` (spec 02): name, default model, default embedding model, default sandbox template, time zone, log retention days.

## 5. Contracts

| Method & path | Notes |
|---|---|
| `GET /api/workspace` · `PUT /api/workspace` | name and settings |
| `GET /api/preferences/{key}` · `PUT /api/preferences/{key}` | JSON validated against the key's schema; `422 invalid_preference` with schema errors; emits `preferences.updated` |
| `GET /api/preferences/schemas/{key}` | the JSON Schema (used by the UI and shown to agents in `update_layout`'s description) |
| `GET/POST /api/slash-commands`, `PUT/DELETE /api/slash-commands/{id}` | name, description, prompt template, optional agent scope |
| `GET /api/secrets` | metadata only: `id, name, kind, hint, description, lastUsedAt, usedBy[]` |
| `POST /api/secrets` · `PUT /api/secrets/{id}` (value and/or description) · `DELETE /api/secrets/{id}` | values are write-only; delete → 409 `secret_in_use` with `usedBy` |
| `POST /api/backup` | `{ passphrase? }` → `202 { backupId }`; creates an archive in `DataDir/backups` |
| `GET /api/backup` · `GET /api/backup/{id}/download` · `DELETE /api/backup/{id}` | |
| `GET /api/workspace/export` | configuration package (zip) |
| `POST /api/workspace/import` | multipart; `?dryRun=true` returns what would be created/updated |
| `GET /api/about` | versions, build info, third-party licenses (generated file) |

`usedBy` for secrets is computed by scanning provider connections, MCP servers, sandbox templates, notification channels and external CLI configs.

## 6. Behavior

### 6.1 Settings navigation (`/settings/[section]`)
General (workspace name, time zone, defaults, retention) · Appearance · Chat · Layout · Model providers (04) · MCP servers (13) · Sandbox templates & engine (09) · Output types (14) · Slash commands · Secrets · Notifications (15) · Sign-in & passkeys (03) · Devices & pairing (03) · Storage & backup · Use otomo from other apps (13) · Diagnostics (18) · About.

### 6.2 Layout editing
- In the UI: the overview page has an "Edit layout" mode — drag to reorder widgets, resize via a size menu, add from a widget picker, remove, configure options; sidebar items reorder by drag; pin/unpin agents from their context menu.
- By agents: `update_layout { patch }` (JSON merge patch on the `layout` document) goes through approval (spec 17); the approval card shows a before/after preview. Validation errors are returned to the agent as tool errors so it can fix the patch. `get_layout` returns the document and the schema.
- Unknown widget types from a newer server are ignored by older clients (forward compatible).

### 6.3 Slash commands
Name `[a-z0-9-]{1,32}`, not clashing with built-ins (spec 19 §6.3). The prompt template supports `{{input}}` (the text after the command), `{{date}}`, and `{{agent.name}}`. Agent-scoped commands only appear in that agent's chats.

### 6.4 Backup and restore
- SQLite mode: the backup task uses the SQLite online backup API to copy `otomo.db` and `knowledge.db` consistently while running, plus `blobs/` and, **only if a passphrase is given**, `keys/` (without keys, secrets in the backup cannot be decrypted — the UI says so). The archive (`.tar.gz`) is encrypted with AES-256-GCM using a key derived from the passphrase (PBKDF2-SHA256, 600,000 iterations, random salt); format documented in `docs/guides/backup-format.md`.
- PostgreSQL mode: the archive contains `blobs/` and `keys/` (with passphrase) and a note; the database must be backed up with `pg_dump` (guide provided).
- Sandbox volumes are not included; each sandbox can be exported separately (`POST /api/sandboxes/{id}/export`, tar of `/home/agent`, warning that it may contain CLI credentials).
- **Restore** is offline only: `otomo-server restore <archive> [--passphrase-file f] --data-dir <dir>` refuses a non-empty data dir unless `--force`. No restore endpoint (too risky while running).
- Scheduled backups: a setting creates a daily backup at a set time, keeping the last N (default 7).

### 6.5 Configuration export/import
The workspace package contains agents (as agent packages, spec 05 §5.2), skills, output types, sandbox templates, jobs (triggers included, webhook tokens excluded), slash commands, MCP server definitions **without secret values** (secret references, including agents' secret variables of spec 32, become named placeholders), and preferences. Import is idempotent by name: existing items are updated only if `?overwrite=true`; missing secrets are listed so the user can create them.

## 7. UI

Settings pages as listed in §6.1, each a form with inline validation and save buttons (no auto-save for multi-field forms; toggles save immediately with a toast). Layout editor on the overview page. Secrets page: table with "used by" chips, create dialog (value field with show/hide), rotate value dialog. Backup page: list with size and date, "Create backup" dialog (passphrase + confirm, warning text), download, delete, schedule settings.

## 8. Configuration & security

- Preferences are validated server-side; agents cannot write preferences except `layout` (through approval).
- Secret values are never returned by any endpoint after creation.
- Backups with keys are only created with a passphrase; download requires a fresh authentication within 10 minutes (re-enter password, or embedded mode).

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| ST-01 ✅ | Workspace settings endpoints + General page | Time zone change affects job schedules (spec 16 test) |
| ST-02 ✅ | Preferences endpoints with JSON Schema validation for `appearance`, `chat`, `layout` | Invalid documents → 422 with schema paths |
| ST-03 ✅ | Appearance and chat settings pages wired to the UI (spec 19 UI-01) | Changes apply live in all open clients (event) |
| ST-04 ✅ | Dashboard widgets (all v1 types) + layout edit mode + sidebar customization | Playwright: add an artifact widget, reorder, reload persists |
| ST-05 ✅ | `get_layout`/`update_layout` workspace tools with approval preview (spec 17 left these two to this task: add them to `WorkspaceControl.Tools` in `src/Otomo.Server/Orchestration/WorkspaceControl.cs`) | Agent patch applies after approval; invalid patch returns a tool error |
| ST-06 ✅ | Slash commands CRUD + composer integration | `/summarize` expands its template with `{{input}}` |
| ST-07 ✅ | Secrets page with `usedBy` | Delete of a used secret shows where it is used |
| ST-08 ✅ | Backup task (SQLite online backup, encryption), list/download/delete, schedule; `otomo-server restore` command | Round trip: backup → restore into a new data dir → server starts with the same agents and readable secrets |
| ST-09 ✅ | Workspace export/import with dry run | Export → import on a fresh server recreates configuration; secrets reported as missing |
| ST-10 ✅ | About page with generated third-party license list | License file generated in CI |

### 9.1 Implementation notes

Clarifications made while implementing spec 20. None changes the behavior above unless it names a decision.

- **Settings navigation.** `/settings` shows General; sections are `/settings/<id>` in the order of §6.1. Sign-in & passkeys (`/settings/sign-in`, spec 03 API-11, D57) and Devices & pairing (`/settings/devices`, spec 03 API-13, D56) follow Secrets: spec 03 owns them, and both show in the browser and the native apps (which add no passkeys). About is the last section. A Layout section holds the sidebar editor (drag to reorder items) next to the overview's edit mode; agents are pinned and unpinned from their menu on the agents page. In the native apps a section "This device" (`/settings/device`, spec 21 NA-09, D43) follows Notifications: settings kept on the device, today the app lock; the browser does not list it.
- **Workspace settings (ST-01).** `GET/PUT /api/workspace` with ETag/If-Match on the workspace's `ConcurrencyStamp`; changing the time zone re-syncs every cron trigger that has no zone of its own through the job scheduler. `PUT` never changes the backup schedule (below) or the speech settings (spec 29 §4.1, saved through `PUT /api/speech/settings`). Settings → Speech (`/settings/speech`, spec 29 §7.2) follows Chat.
- **Preference documents (ST-02).** A key nobody saved returns its default with `isDefault: true` and ETag `"0"`. `appearance` and `chat` are merged over their defaults, so partial documents are valid; `layout` is stored as a whole. Defaults: `fontSize` 16 and `codeTheme` `github` (the dark variant follows the theme). `appearance` also stores `rightPanelWidth` (UI-01 kept it on the device). Invalid documents are `422 invalid_preference` with `errors` keyed by JSON pointer. `UserPreference`, `Workspace`, `SlashCommand` and `Secret` got a `ConcurrencyStamp` for ETags (migration `SettingsConcurrencyStamps`, both providers).
- **Accent (clarification).** §4.1's example uses `accent: "#4f46e5"`; spec 19 UI-01 already had named accents (`violet`, `blue`, `teal`, `green`, `orange`, `rose`) mapped to theme tokens with checked contrast, so the schema keeps the names. Appearance values UI-01 kept in `localStorage` are saved to the server once, on the first load, and then removed.
- **Custom accent.** Later the owner asked for any accent color, as §4.1's example has it. `accent` is a named preset or `#rrggbb` in lower case; the palette is built from that color's OKLCH hue with the fixed lightness and chroma of `layout.css`, so a custom color keeps the contrast every hue already meets (checked for all 360 hues: at least 4.74:1 for primary text and buttons in light, 6.07:1 in dark). Settings → Appearance shows a color picker after the presets, previews the hue while it is open and saves when it closes; the swatch shows the accent the app will use, not the raw color.
- **Live changes (ST-03).** Saves publish `preferences.updated { key }` to the user; other open clients reload that key. Saves go one after another, each with every change made so far and the latest ETag; a conflict reloads the server's copy and applies the pending changes again.
- **Widgets (ST-04).** All v1 types are built. The server schema accepts only the known widget types (validation errors name the path); the client ignores types it does not know, so an older client shows a newer layout without them. A widget may carry an optional `title`. `usage` needs spec 18 OB-05 and shows "available with spec 18" until then (noted in spec 18 OB-07). `artifact` and `pinnedArtifacts` reuse the spec 14 artifact viewer; `quickPrompt` creates a thread and submits through the thread submission API.
- **Layout tools (ST-05, D34).** `get_layout` returns the document and its schema; `update_layout { patch }` applies a JSON merge patch to the layout of the workspace owner (the only user in v1) and is always approval-gated. The preview (before/after) is computed when the approval is asked for and shown on the card. After approval the patch is applied to the document as it is then, validated, and saved with the stamp just read, so a change the user makes in between is a conflict, never overwritten. Invalid patches are tool errors with the schema paths. `/mcp` users get the same two tools.
- **Slash commands (ST-06).** Names are lowercased and trimmed; the built-in names `new`, `stop`, `terminal`, `files`, `artifacts`, `plan`, `settings` and `trace` are reserved (`409 reserved_name`). At most 500 commands. `GET /api/slash-commands?agentId=` returns the commands for all agents plus that agent's. The composer expands the template on send; a template without `{{input}}` gets the input appended below it; unknown placeholders stay as written.
- **Secrets (ST-07).** `usedBy` lists `{ kind, id, name }` with kinds `providerConnection`, `mcpServer`, `sandboxTemplate`, `notificationChannel` and `agent` (an external CLI's API key). Deleting a used secret is `409 secret_in_use` with the same `usedBy`. A rotation replaces the value and keeps the ID; `hint` shows the last four characters.
- **Backups (ST-08).** Backups are listed from JSON metadata files next to the archives in `DataDir/backups` (not database rows, so a restored database does not list backups that are not there). One backup runs at a time (`409 backup_in_progress`); passphrases need at least 8 characters. `knowledge.hnsw/` is copied as files after the knowledge database snapshot. The schedule lives in `Workspace.Settings.Backup` and is changed only through `GET/PUT /api/backup/schedule`; its passphrase is stored as the secret `backup/scheduled-passphrase`. A scheduled backup runs at the first scheduler tick (once a minute) after its time in the workspace time zone, if none ran since (two checks at once start only one); only scheduled backups count toward "keep the last N". Archives are named by the second; another backup of the same second gets a number (`-2`).
- **Fresh authentication (D35).** `POST /api/auth/confirm { password }` marks the session (cookie claim, or the device for device tokens) as freshly authenticated for 10 minutes; embedded mode always is. Backup download needs it (`403 reauthentication_required` otherwise); the UI asks for the password and retries.
- **Restore.** `otomo-server restore` is dispatched in `Program.cs` before the web host starts. It extracts into a staging folder inside the data dir, checks every path and the manifest, and only then moves the files into place; a wrong passphrase or damaged archive leaves the target untouched. Exit codes: 0 restored, 1 failed, 2 usage. Format and PostgreSQL steps: `docs/guides/backup-format.md`.
- **Workspace package (ST-09).** The zip holds `workspace.json` (schema `otomo.workspace/v1`), `agents/<slug>.zip` (agent packages without embedded skills, output types or templates: those travel once at workspace level), `skills/<name>.zip`, one JSON file per output type, sandbox template, MCP server and job, `slash-commands.json`, `preferences/<key>.json` (the exporting user's saved documents) and, since spec 26 HD-10, `home/<author>/<name>.zip` with `home/sources.json` (home packs, spec 26 §6.9). Built-in skills, output types and templates are left out. Secret references are `{ "secret": "<name>" }`; OAuth tokens of MCP servers are not exported (the user signs in again). Each item goes through the service that owns it, with the same validation as the UI. Import order: skills, output types, templates, MCP servers, agents (delegation targets first), jobs, slash commands, home packs, preferences. Agents and jobs match by name among unarchived items, the rest by name. With `overwrite`, an agent gets a new version; a job's cron and manual triggers are replaced while an existing webhook trigger keeps its token; a webhook trigger created by an import gets a new token (rotate it to see the URL). What needs a missing secret is imported without it (an MCP server disabled, a bearer token dropped to no auth, a repo without credentials) and the secret is listed with its users. Agent and job IDs inside preferences are mapped to the imported ones. A fixed-thread job becomes new-thread-per-run (threads are not exported). An item that fails validation is reported as `Error` and the import goes on. A dry run only looks up names and changes nothing. The UI is a card on the Storage & backup page.
- **About (ST-10).** `GET /api/about` returns the server version, commit, API version, runtime, OS, database provider and mode, and the license list without texts; `GET /api/about/license?ecosystem=&name=&version=` returns one package's text (the full list is about 660 KB). The list is generated by `node scripts/gen-licenses.mjs` (Node built-ins and `dotnet list package`, no new packages) from the NuGet packages of `Otomo.Server.Host` and `Otomo.Sandboxd` and the npm runtime dependencies of `web/` plus `svelte` and `@sveltejs/kit`, whose runtime is bundled. It is committed as `src/Otomo.Server/About/third-party-licenses.json`, embedded in the server, and CI regenerates it and fails if it differs.

## 10. Tests

- Schema validation unit tests with valid/invalid fixtures.
- Backup round-trip integration test (SQLite).

## 11. Open questions / later

- Per-device preferences (e.g. different layout on mobile).
- Custom widgets defined by agents as small HTML artifacts rendered in sandboxed iframes. → Spec 26 (script blocks).
- Theme packs. → Spec 26 (themes and packs).
