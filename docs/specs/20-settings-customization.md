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
General (workspace name, time zone, defaults, retention) · Appearance · Chat · Layout · Model providers (04) · MCP servers (13) · Sandbox templates & engine (09) · Output types (14) · Slash commands · Secrets · Notifications (15) · Devices & pairing (03) · Storage & backup · Use otomo from other apps (13) · Diagnostics (18) · About.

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
The workspace package contains agents (as agent packages, spec 05 §5.2), skills, output types, sandbox templates, jobs (triggers included, webhook tokens excluded), slash commands, MCP server definitions **without secret values** (secret references become named placeholders), and preferences. Import is idempotent by name: existing items are updated only if `?overwrite=true`; missing secrets are listed so the user can create them.

## 7. UI

Settings pages as listed in §6.1, each a form with inline validation and save buttons (no auto-save for multi-field forms; toggles save immediately with a toast). Layout editor on the overview page. Secrets page: table with "used by" chips, create dialog (value field with show/hide), rotate value dialog. Backup page: list with size and date, "Create backup" dialog (passphrase + confirm, warning text), download, delete, schedule settings.

## 8. Configuration & security

- Preferences are validated server-side; agents cannot write preferences except `layout` (through approval).
- Secret values are never returned by any endpoint after creation.
- Backups with keys are only created with a passphrase; download requires a fresh authentication within 10 minutes (re-enter password, or embedded mode).

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| ST-01 | Workspace settings endpoints + General page | Time zone change affects job schedules (spec 16 test) |
| ST-02 | Preferences endpoints with JSON Schema validation for `appearance`, `chat`, `layout` | Invalid documents → 422 with schema paths |
| ST-03 | Appearance and chat settings pages wired to the UI (spec 19 UI-01) | Changes apply live in all open clients (event) |
| ST-04 | Dashboard widgets (all v1 types) + layout edit mode + sidebar customization | Playwright: add an artifact widget, reorder, reload persists |
| ST-05 | `get_layout`/`update_layout` workspace tools with approval preview (spec 17 left these two to this task: add them to `WorkspaceControl.Tools` in `src/Otomo.Server/Orchestration/WorkspaceControl.cs`) | Agent patch applies after approval; invalid patch returns a tool error |
| ST-06 | Slash commands CRUD + composer integration | `/summarize` expands its template with `{{input}}` |
| ST-07 | Secrets page with `usedBy` | Delete of a used secret shows where it is used |
| ST-08 | Backup task (SQLite online backup, encryption), list/download/delete, schedule; `otomo-server restore` command | Round trip: backup → restore into a new data dir → server starts with the same agents and readable secrets |
| ST-09 | Workspace export/import with dry run | Export → import on a fresh server recreates configuration; secrets reported as missing |
| ST-10 | About page with generated third-party license list | License file generated in CI |

## 10. Tests

- Schema validation unit tests with valid/invalid fixtures.
- Backup round-trip integration test (SQLite).

## 11. Open questions / later

- Per-device preferences (e.g. different layout on mobile).
- Custom widgets defined by agents as small HTML artifacts rendered in sandboxed iframes.
- Theme packs.
