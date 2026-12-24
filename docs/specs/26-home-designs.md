# 26 — Home designs: themes, templates, blocks and packs

## 1. Goal & scope

Today the home page (`/`) is the room (spec 23 §7.2) with a board of widgets below it (spec 20 §4.1). Users can add, remove, resize and reorder widgets, and that is all. This spec makes the home page **fully customizable** in what it shows, how it is arranged and how it looks, by the user and by agents. A wall display for a team of research agents, a synthwave command center, a fantasy war table, a starship console, a terminal, a kanban board of threads, a pixel-RPG party screen: all are home designs, and each one can be shared.

- **Content.** Everything the app knows can be placed on the home page: agents and their avatars, the room, prompts and composers, live screens of agent computers, delegations, knowledge bases, chats and threads, artifacts, jobs, the inbox, usage, notes, and blocks that someone else wrote.
- **Arrangement.** A grid that the user drags and resizes, or a template of HTML and Liquid for complete freedom.
- **Look.** Themes: design tokens, fonts, backgrounds and CSS. A theme can restyle the home page only, or set the app's tokens everywhere.
- **Agents as designers.** Agents read, validate and write designs with dedicated tools, and a built-in skill teaches them the format.
- **Sharing.** Designs, themes and blocks travel in **packs**: a zip with a manifest. Packs install from a file, a URL or a gallery, and an agent can install one from a link.

**In scope:** the pack format and its storage with versions, themes, home designs (grid and template), the block catalog, script blocks and their message protocol, the home data model, validation and sanitizing, the SPA renderer and editors, the `home` preference, sharing (export, import, URL, gallery indexes), the agent tools and skill, built-in designs, and the security model.

**Out of scope:**
- Customizing pages other than the home page beyond theme tokens (agent spaces, chat, settings keep their layout).
- A hosted community gallery. This spec defines the index format so one can exist (§6.9); running it is not part of otomo.
- Sounds, avatar skins that replace the avatomo face (D65), and per-agent custom pages (§11).

## 2. Depends on

- 02 (blob store, `UserPreference`), 03 (API conventions, events), 05 (agent configuration, `WorkspaceControl`), 10 (the screen stream of agent computers), 11 (knowledge bases), 12 (built-in skills), 14 (HTML artifacts in sandboxed frames, spec 14 §8 and §9.1), 15 (approvals, D34 previews), 16 (jobs), 17 (status registry, delegations, workspace-control tools), 19 (shell, tokens, `NativeBridge`), 20 (preferences, layout, workspace package), 23 (rail, room, avatars), 25 (`apiVersion`).
- Decisions: D16 (untrusted content), D34 (approval previews), D60 (server images in native apps), D63–D65 (rail, room, avatars), and the new D70–D72.

## 3. Concepts

All terms are in the glossary under "Home designs (spec 26)".

- **Pack** (`HomePack`): the unit of storage and sharing. A folder of files with a manifest `pack.json` (§4.1). It holds any number of themes, designs and script blocks, plus assets and preview images. Every save makes a new immutable **pack version**, so every change can be reverted.
  - **Built-in pack** `otomo`: shipped with the server, read-only, updated with the server.
  - **Local pack** `local`: one per workspace, created on first use. Everything the user or an agent makes lives here. Editing a design of another pack first copies it into the local pack (**clone to customize**), so installed packs stay as their authors made them and can be updated.
  - **Installed packs**: imported from a zip, a URL or a gallery. Read-only; updated by installing a newer version.
- **Theme**: the look. **Tokens** (validated values such as colors, radii, fonts, density) plus optional **surface CSS**, a background and fonts. Tokens can apply app-wide; CSS never leaves the home surface (D70).
- **Home design** (short: design): what `/` shows. A theme reference plus a layout of kind `grid` (blocks placed on a 12-column grid) or `template` (Liquid and HTML with `<otomo-block>` elements).
- **Home surface**: the element that renders a design: the main area right of the rail. Theme CSS and template HTML apply only inside it. The rail, the phone tabs and the connection indicator stay outside it and always show (D70).
- **Block**: one unit of content. **Built-in blocks** are Svelte components of the SPA (§5.4). **Script blocks** are HTML and JavaScript from a pack, run in a sandboxed frame that has no network and talks to the host only through the **block protocol** (§5.6). The spec 20 widgets are built-in blocks; the board of widgets is the `board` block.
- **Home data**: the read-only data model that templates and script blocks see (§5.3): the user's agents with their status, the inbox, threads, delegations, jobs, artifacts, knowledge bases, prompts and usage. Never secrets, never message content beyond what the home page already shows.
- **Intent**: what a template link or script block asks the host to do: navigate, open a composer prefilled, open an external link. Navigation runs at once; anything that acts or leaves the app needs a click in a dialog the host draws (§6.6).
- **Safe mode**: the built-in "Room" design with the default theme, whatever is configured. `/?safe` or `Ctrl/Cmd+Shift+H` turns it on for the tab; a design that fails to render falls back to it with a banner.
- **Gallery index**: a JSON file that lists packs with preview images and download URLs (§6.9). The server reads the indexes it is configured with; there is no built-in index.

## 4. Data model

### 4.1 Pack layout and manifest

```
pack.json                       manifest (schema otomo.pack/v1)
README.md                       optional, shown on the pack page
themes/<name>.json              theme documents (§4.3)
themes/<name>.css               optional surface CSS of a theme
designs/<name>.json             design documents (§4.4)
designs/<name>.liquid           template of a template design
designs/<name>.css              optional CSS of a template design
blocks/<name>/block.json        script block manifest (§4.5)
blocks/<name>/index.html        its document (scripts and styles inline or as files of the block folder)
assets/**                       images, fonts (§8.3)
previews/<name>.webp|png        preview images (1600×1000 recommended)
```

```jsonc
// pack.json
{
  "schema": "otomo.pack/v1",
  "name": "synthwave",                      // [a-z0-9-]{1,40}; key = "<author.id>/<name>"
  "title": "Synthwave",
  "version": "1.2.0",                       // SemVer
  "description": "Neon grid, chrome type and a sunset behind your crew.",
  "author": { "id": "nor0x", "name": "…", "url": "https://…" },  // id [a-z0-9-]{1,40}
  "license": "MIT",
  "homepage": "https://github.com/…",
  "homeApi": 1,                              // block protocol, data model and template rules this pack was made for
  "tags": ["dark", "retro", "neon"],
  "themes":  [{ "name": "synthwave", "title": "Synthwave", "file": "themes/synthwave.json" }],
  "designs": [{ "name": "command-center", "title": "Command center", "file": "designs/command-center.json",
                "preview": "previews/command-center.webp" }],
  "blocks":  [{ "name": "radar", "title": "Agent radar", "file": "blocks/radar/block.json" }],
  "dependencies": { "pixelkit/sprites": "^1.0.0" }   // other packs whose themes or blocks this pack references
}
```

**References** between items use `<packKey>#<name>`: `otomo/otomo#room`, `nor0x/synthwave#synthwave`. Inside a pack, the bare `name` refers to the same pack. The built-in pack's key is `otomo/otomo`; the local pack's is `local/local`.

### 4.2 Entities (spec 02 conventions, workspace-scoped)

| Entity | Fields |
|---|---|
| `HomePack` | `Id`, `WorkspaceId`, `Key` (unique per workspace), `Kind` (`BuiltIn`, `Local`, `Installed`), `Title`, `Author`, `Version` (SemVer from the manifest), `CurrentVersionNumber`, `Source` (`{ kind: file|url|gallery, url?, indexUrl?, sha256 }`, for updates), `InstalledAt`, `UpdatedAt`, `ConcurrencyStamp` |
| `HomePackVersion` | `Id`, `PackId`, `Number` (1, 2, …), `ManifestJson`, `Files` (JSON list of `{ path, size, sha256, mediaType }`; bytes in the blob store by hash), `ChangeNote`, `CreatedBy` (`user` or agent ID), `CreatedAt` |

The built-in pack is not stored: the server serves it from embedded files. Installed and local packs keep their last 50 versions; older versions are deleted by retention, never the current one. Assets are deduplicated by the blob store.

### 4.3 Theme document

```jsonc
// themes/synthwave.json
{
  "title": "Synthwave",
  "scheme": "dark",                         // "light" | "dark" | "both" (then tokens.light and tokens.dark)
  "tokens": {
    "background": "#120428", "foreground": "#f8e9ff", "muted": "#2a0f4f", "muted-foreground": "#c9a8f0",
    "surface": "#1b0838", "surface-foreground": "#f8e9ff", "border": "#ff2bd666", "primary": "#ff2bd6",
    "primary-foreground": "#120428", "ring": "#21f6ff",
    "status-running": "#21f6ff", "status-idle": "#9d7bd8", "status-error": "#ff5470", "status-waiting": "#ffd166",
    "radius": "2px", "density": "compact",
    "font-body": "asset:assets/fonts/Monoton.woff2", "font-heading": "asset:assets/fonts/Monoton.woff2",
    "font-mono": "system-mono", "shadow": "0 0 24px #ff2bd655"
  },
  "background": { "image": "asset:assets/grid.webp", "size": "cover", "position": "bottom", "overlay": "#12042899" },
  "css": "themes/synthwave.css",            // optional surface CSS
  "appWide": true                           // the user may apply its tokens to the whole app (§6.7)
}
```

Token names are the SPA's theme variables in `web/src/routes/layout.css` (spec 19 §7) without the `--`, plus `font-body`, `font-heading`, `font-mono` and `shadow`, which this spec adds. A new `web/src/lib/home/tokens.ts` lists the variables a theme may set; the server's theme schema is generated from it. `--accent-hue` is not a token: a theme sets the colors themselves. Values: colors in any CSS color syntax without `url()`; lengths in `px`, `rem`, `em`; fonts as `asset:` paths of `woff2` files or one of the built-in names (`system-sans`, `system-serif`, `system-mono`, `inter`, `jetbrains-mono`). A theme without a token takes the default theme's value.

### 4.4 Design document

```jsonc
// designs/command-center.json — grid
{
  "title": "Command center",
  "description": "Everything at once on a wall display.",
  "theme": "synthwave",                     // "<pack>#<name>", bare name in this pack, or omitted: the user's app theme
  "layout": {
    "kind": "grid",
    "columns": 12, "rowHeight": 72, "gap": 12,    // rowHeight 24–240, gap 0–48
    "blocks": [
      { "id": "hello",  "type": "greeting", "x": 0, "y": 0, "w": 8,  "h": 1 },
      { "id": "clock",  "type": "clock",    "x": 8, "y": 0, "w": 4,  "h": 1, "options": { "format": "HH:mm" } },
      { "id": "room",   "type": "room",     "x": 0, "y": 1, "w": 8,  "h": 5, "options": { "composer": false } },
      { "id": "needs",  "type": "inbox",    "x": 8, "y": 1, "w": 4,  "h": 3 },
      { "id": "scr1",   "type": "screen",   "x": 0, "y": 6, "w": 4,  "h": 3, "options": { "agent": "@browser" } },
      { "id": "deleg",  "type": "delegations", "x": 4, "y": 6, "w": 4, "h": 3 },
      { "id": "radar",  "type": "script:radar", "x": 8, "y": 4, "w": 4, "h": 5, "frame": "bare" },
      { "id": "ask",    "type": "composer", "x": 0, "y": 9, "w": 12, "h": 1 }
    ],
    "phone": "stack"                        // "stack" (blocks in y, x order, natural heights) | "fallback" (the Room design on phones)
  }
}

// designs/party.json — template
{
  "title": "Party",
  "theme": "pixel",
  "layout": { "kind": "template", "template": "designs/party.liquid", "css": "designs/party.css" }
}
```

Block placement in a grid: `x` 0–11, `w` 1–12, `h` 1–24 rows; blocks may not overlap; `id` `[A-Za-z0-9_-]{1,40}` unique. Optional per block: `title`, `frame` (`card` default, `bare`, `none`), `class` (CSS classes from the theme or design CSS, `[a-z0-9_ -]{0,80}`), `options` (validated by the block's option schema). `type` is a built-in block name (§5.4) or `script:<name>` (this pack) or `script:<pack>#<name>`.

Limits: 60 blocks per design; template ≤ 256 KB; CSS ≤ 256 KB per file; 8 script blocks visible at once (§6.8).

### 4.5 Script block manifest

```jsonc
// blocks/radar/block.json
{
  "title": "Agent radar",
  "description": "Agents as blips; busy agents pulse.",
  "entry": "index.html",
  "data": ["agents", "delegations"],        // home data scopes it may read (§5.3)
  "intents": ["navigate", "compose"],       // intents it may ask for (§6.6)
  "storage": true,                          // per-instance storage, 64 KB (§5.6)
  "options": { "type": "object", "properties": { "sweepSeconds": { "type": "integer", "minimum": 1, "maximum": 30 } } },
  "minSize": { "w": 2, "h": 2 },
  "background": "transparent"               // or "theme": the host paints the card behind it
}
```

### 4.6 Preferences

New preference key **`home`** (spec 20 §4.1; its own key so that older clients that save the whole `layout` document cannot erase it):

```jsonc
{
  "designId": "nor0x/synthwave#command-center",   // null or missing: otomo/otomo#room
  "phoneDesignId": null,                          // null: the same design (its phone rule applies)
  "kiosk": { "hideRail": false }                  // only in kiosk mode (§6.5)
}
```

**`appearance`** gains `appTheme` (`theme` already holds light, dark or system): `null` (the default theme) or a theme reference whose `appWide` is true (§6.7). The `layout` preference is unchanged: the rail stays there, and `home.widgets` remains the content of the `board` block.

## 5. Contracts

### 5.1 Endpoints

| Method & path | Notes |
|---|---|
| `GET /api/home/packs` | cursor list: key, kind, title, author, version, counts, preview URLs |
| `GET /api/home/packs/{id}` | manifest, current version, items, `updateAvailable` (from its source, §6.9) |
| `GET /api/home/packs/{id}/versions` | versions with change note, author, date |
| `GET /api/home/packs/{id}/versions/{n}/files/{**path}` | one file; `n` may be `current`. Text, images and fonts with `nosniff`; `.html` is never served here (§5.6) |
| `PUT /api/home/packs/{id}/files` | local pack only. `{ files: { path: content \| null }, changeNote }` (null deletes; binary as `{ base64 }`); `If-Match`; validates the whole pack (§6.3) and saves a new version or answers `422 invalid_pack` with `errors[]` and `warnings[]` |
| `POST /api/home/packs/{id}/validate` | the same body as `PUT …/files`, saves nothing; `200 { valid, errors[], warnings[], removed[] }` |
| `POST /api/home/packs/{id}/preview?design=` | local pack: the same body, saves nothing; `200` a design of the pack resolved as `GET /api/home/designs/resolve` answers it, with the body's files laid over the saved ones (the editor's live preview, §6.4) |
| `POST /api/home/packs/{id}/versions/{n}/restore` | local pack: a new version with the files of `n` |
| `POST /api/home/designs/clone` | `{ ref, newName? }` → copies a design (and its theme and script blocks, if not in the local pack) into the local pack; `201 { ref }` |
| `POST /api/home/packs/import` | multipart zip (field `package`); `?dryRun=true` → `200 PackImportPreview` (manifest, items, data scopes and intents of its script blocks, dependencies found and missing, whether it replaces an installed version); without → `201`; an older version than installed needs `?downgrade=true` (else `409 downgrade_required`) |
| `POST /api/home/packs/import-url` | `{ url, sha256?, dryRun?, downgrade? }`: the server downloads the zip (§8.4) and continues as `import` |
| `POST /api/home/packs/{id}/check-update` | installed packs with a URL source: reads the source again; `200 { current, latest, updateAvailable }` (installing is an `import-url` of the source) |
| `GET /api/home/packs/{id}/export` | zip of the current version; for the local pack `?name=&author=&version=` (and `title`, `license`, `description`), and `?items=` limits it to some designs (their themes, blocks and assets come along) |
| `DELETE /api/home/packs/{id}` | installed packs; users of the pack's design fall back to Room. The local pack cannot be deleted, only emptied. |
| `GET /api/home/catalog` | built-in blocks with option schemas and data needs, token names, the home data JSON Schema, the template allow-list (§8.2), sample home data for previews, `homeApi` |
| `GET /api/home/app-themes` | the themes that qualify as `appearance.appTheme` (§6.7): `appWide` and passing contrast, each with its tokens as the app applies them |
| `GET /api/home/data` | `HomeDataDto` (§5.3) for the caller; `?scopes=` limits it |
| `GET /api/home/designs/resolve?ref=&version=` | a design ready for the home surface (§6.1): the design, its theme's tokens per scheme, background and fonts with asset URLs, the template, and the theme's and design's CSS sanitized and scoped by the server (§8.1); `version` picks a version of the design's pack |
| `GET /api/home/assets/{sha256}` | an asset by hash, `Cache-Control: immutable`, only if a pack of this workspace has it; SVG with the passive-content CSP (`ArtifactEndpoints.PassiveContentCsp`) |
| `GET /api/home/blocks/{packId}/{version}/{name}/frame` | the script block document (§5.6) |
| `GET /api/agents/{id}/computer/snapshot` | a JPEG of the agent computer's screen (spec 10), at most 640 px wide, `404 no_screen` when the sandbox is not running or has no display; never starts or wakes a sandbox and does not count as activity for the reaper |
| `GET /api/home/gallery` | entries from the configured indexes (§6.9), cached 1 hour; `?q=&tag=&cursor=` |
| `GET /api/home/gallery/previews/{hash}` | a preview image of an entry (by the SHA-256 of its URL), loaded by the server (§6.9) |
| `POST /api/home/gallery/install` | `{ indexUrl, key, dryRun?, downgrade? }`: the entry's zip as an `import-url` with the entry's `sha256`; the source is `{ kind: gallery, url, indexUrl }` |

Errors use Problem Details with `errorCode`: `invalid_pack`, `pack_read_only`, `pack_not_found`, `item_not_found`, `pack_too_large`, `download_failed`, `checksum_mismatch`, `invalid_pack_zip`, `invalid_url`, `blocked_destination`, `downgrade_required`, `reserved_key`, `unknown_gallery`, `gallery_entry_not_found`, `preview_not_found`, `preview_unavailable` (502), `invalid_app_theme` (an `appearance.appTheme` that does not qualify, §6.7), `newer_home_api` (the pack needs a newer otomo), `dependency_missing` (warning on import, error on activation).

Events: `home.pack.updated { packId, version }` to the workspace; `preferences.updated { key: "home" }` as in spec 20.

### 5.2 Configuration (`Otomo:Home`)

| Key | Default | Meaning |
|---|---|---|
| `Otomo:Home:GalleryIndexes` | `[]` | URLs of gallery indexes (§6.9). Empty: no Gallery tab. |
| `Otomo:Home:AllowUrlImport` | `true` | Whether packs may be imported from URLs (by the user or an agent). |
| `Otomo:Home:MaxPackBytes` | `26214400` | Largest pack zip, unpacked size counted (25 MB). |

### 5.3 Home data (`HomeDataDto`, version `homeApi` 1)

One model for templates, script blocks and the server's validation. Each top-level property is a **scope**. The C# DTO is the source; `GET /api/home/catalog` returns its JSON Schema, and the generated TypeScript type is the client's.

| Scope | Content |
|---|---|
| `user` | `name`, `partOfDay` (`morning`/`afternoon`/`evening`/`night`), `greeting` (localized), `locale`, `timeZone` |
| `workspace` | `name` |
| `now` | ISO time; the host refreshes it every minute |
| `agents` | in rail order: `id`, `slug`, `name`, `description`, `status`, `group` (`needsYou`/`working`/`around`/`resting`, spec 23), `activity`, `activitySince`, `lastActiveAt`, `avatarSeed`, `pending` (input requests), `delegatingTo[]` (agent IDs), `hasComputer`, `screen` (`live`/`asleep`/`none`), `stats` (`threads`, `runsToday`, `tokensToday`, `costToday`) |
| `inbox` | `count`, `items[]` (first 20: `id`, `kind`, `agentId`, `summary`, `createdAt`) |
| `threads` | `recent[]` (50, newest first: `id`, `title`, `agentId`, `guestIds[]`, `state` (`running`/`waiting`/`idle`/`failed`), `updatedAt`, `lastMessagePreview` (120 characters, the text the thread list already shows)) |
| `delegations` | active and from the last 24 h: `id`, `fromAgentId`, `toAgentId`, `mode`, `state`, `task` (first 120 characters), `startedAt`, `endedAt` |
| `jobs` | `upcoming[]` (10: `id`, `name`, `agentId`, `nextRunAt`), `recent[]` (10 runs: `jobId`, `state`, `endedAt`) |
| `artifacts` | `pinned[]`, `recent[]` (20: `id`, `title`, `kind`, `agentId`, `updatedAt`, `thumbnailUrl`) |
| `knowledge` | `bases[]`: `id`, `name`, `documents`, `entities`, `updatedAt`, `agentIds[]` |
| `prompts` | slash commands (spec 20 §6.3): `id`, `name`, `description`, `agentId` |
| `usage` | `today`, `week` (`tokens`, `cost`, `currency`), `byAgent[]` for the week |

The client keeps it live: it loads `GET /api/home/data` with the scopes the design uses (found by the renderer from the template's variables and the blocks' declared scopes) and applies the events that already exist (`agent.status`, `run.*`, `input.*`, `job.*`, `artifact.*`, `knowledge.*`, `thread.*`), refetching a scope at most every 2 seconds when an event cannot be applied in place.

### 5.4 Built-in blocks

Every block takes `title` and `frame`; options are listed. All of them render with the theme's tokens, so a theme restyles them without CSS.

| Block | Shows | Options |
|---|---|---|
| `room` | the spec 23 room (needs you, working, around, resting) | `groups[]`, `composer` (bool), `avatarSize` |
| `board` | the spec 20 widget board of the `layout` preference, with its own Arrange mode | — |
| `agents` | agents as a list, grid or row of avatars | `agents[]` (refs; default all), `group`, `view` (`grid`/`list`/`row`), `show[]` (`activity`, `stats`, `description`) |
| `agent` | one agent: avatar, name, status, activity, actions | `agent`, `size`, `actions[]` (`chat`, `newThread`, `profile`, `computer`) |
| `agent-avatar` | the living avatar alone | `agent`, `size` (24–256), `expression` (`auto` or a fixed one) |
| `greeting` | "Good evening, Sam" and the date | `format` |
| `composer` | the crew composer (spec 23 §7.2) | `agent` (fixed recipient), `placeholder` |
| `quick-prompt` | spec 20 `quickPrompt` | `agent`, `placeholder` |
| `prompts` | buttons for slash commands; a click opens the composer with the command, the user sends | `prompts[]`, `agent` |
| `thread` | a live view of one thread: messages, tool cards compact, the status line; read-only, "Open" goes to the chat | `thread` (ID) or `agent` + `latest: true`, `maxMessages` |
| `threads` | recent threads, optionally as kanban columns by state | `view` (`list`/`kanban`), `agent`, `limit` |
| `screen` | the agent computer's screen (§6.8): a live view or snapshots | `agent`, `mode` (`live`/`snapshot`), `interval` (5–300 s) |
| `delegations` | the delegation graph: avatars joined by lines, active ones animated | `scope` (`active`/`24h`), `layout` (`graph`/`list`) |
| `knowledge-base` | a knowledge base: stats, recent documents, a search box that opens the graph explorer with results | `base`, `search` (bool) |
| `inbox`, `running-now`, `upcoming-jobs`, `job-status`, `usage`, `pinned-artifacts`, `artifact`, `markdown` | the spec 20 widgets of the same meaning | as in spec 20 |
| `clock` | time, optionally with a second time zone | `format`, `timeZone` |
| `image` | an asset of the pack | `src` (`asset:` path), `fit`, `alt` |
| `link` | a navigation button (§6.6) | `to`, `label`, `icon` |

Block names in templates are the names above (`<otomo-block type="agent-avatar" agent="@ada" size="96">`). Agent refs are `@slug` or an ID. A block whose referenced agent, thread or base does not exist shows a small "not found" frame instead of failing the page.

### 5.5 Template language

- **Liquid** (Shopify dialect) rendered in the browser by `liquidjs` (new npm dependency, MIT) with `outputEscape: "escape"`, strict filters and lenient variables; validated on the server by Fluid (`Fluid.Core`, new NuGet dependency, MIT) with the same configuration. Tags: `if`, `unless`, `case`, `for` (with `limit`, `offset`, `reversed`), `assign`, `capture`, `comment`, `raw`. No `include`, `render`, `layout` or custom tags in `homeApi` 1. Filters: the standard Liquid filters common to both engines (listed in the catalog) plus `relative_time`, `duration`, `status_label`, `number_short`, `money`, `agent` (ref → agent object).
- **Liquid output only in text and attribute values.** Liquid inside a tag name, attribute name or `<style>` element is a validation error. This lets the server sanitize the template source (§8.2) and the client sanitize the output with the same rules.
- **Bindings** read the home data (§5.3) and `options` (a design may declare `"options"` the user sets in the editor, e.g. a title).
- **Elements**: the allow-listed HTML (§8.2), `<otomo-block type="…" …attributes = options>`, `<otomo-link to="…">` (§6.6). `style` attributes are allowed and sanitized like surface CSS; `--custom-properties` with bound values (`style="--hp: {{ agent.stats.tokensToday | divided_by: 1000 }}%"`) are the way to drive CSS from data.
- **Example** (`designs/party.liquid`):

```liquid
<header class="hud">
  <h1>{{ user.greeting }}, {{ user.name }}</h1>
  <otomo-block type="clock" format="HH:mm" frame="none"></otomo-block>
</header>
<ol class="party">
  {% for agent in agents limit: 6 %}
  <li class="slot status-{{ agent.status | downcase }}">
    <otomo-block type="agent-avatar" agent="{{ agent.id }}" size="72" frame="none"></otomo-block>
    <strong>{{ agent.name }}</strong> <small>Lv. {{ agent.stats.threads }}</small>
    <div class="bar" style="--fill: {{ agent.stats.runsToday | times: 10 | at_most: 100 }}%"></div>
    <p>{{ agent.activity | default: "Resting" }}</p>
    <otomo-link to="agent" agent="{{ agent.id }}">Talk</otomo-link>
  </li>
  {% endfor %}
</ol>
{% if inbox.count > 0 %}<otomo-link to="inbox" class="alert">! {{ inbox.count }} waiting</otomo-link>{% endif %}
<otomo-block type="composer" placeholder="What should the party do?"></otomo-block>
```

### 5.6 Script blocks and the block protocol (`homeApi` 1)

- **Frame.** `<iframe sandbox="allow-scripts">` (opaque origin, no `allow-same-origin`, `allow-popups`, `allow-forms` or `allow-top-navigation`), loaded like HTML artifacts (spec 14 §9.1): `src` = the frame endpoint in the browser, the web host's frame route `/_frame/…` in the native apps, which fetches the document with the bearer token (D73). The frame endpoint inlines the block's files that `index.html` references (scripts, styles) and the SDK, and sends `Content-Security-Policy: sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: blob:; font-src data: blob:; media-src data: blob:; connect-src 'none'; form-action 'none'; base-uri 'none'`. The block has no network: data and assets come through the protocol.
- **Messages** are `postMessage` objects `{ otomo: 1, type, … }`. The host accepts messages only from its own frame's `contentWindow` and ignores unknown types.

| Direction | `type` | Body |
|---|---|---|
| host → block | `init` | `{ instanceId, options, data, tokens, scheme, locale, reducedMotion, size }`; `data` has only the declared scopes |
| host → block | `data` | `{ scope, value }` when a scope changed (at most 4 per second per scope) |
| host → block | `theme` | `{ tokens, scheme }` |
| host → block | `visibility` | `{ visible }`; hidden blocks should stop animating |
| host → block | `asset` | `{ requestId, path, mediaType, bytes }` (an `ArrayBuffer`, transferred) |
| host → block | `storage` / `result` | `{ requestId, value }` / `{ requestId, ok, error? }` |
| block → host | `ready` | — (the host sends `init` after it; a block that is not ready in 10 s shows an error frame) |
| block → host | `resize` | `{ height }` in grid cells of `h: "auto"` blocks and in templates |
| block → host | `asset` | `{ requestId, path }`: a file of its own pack's `assets/` |
| block → host | `storage.get` / `storage.set` | `{ requestId, value? }`; JSON, 64 KB per block instance and user |
| block → host | `intent` | `{ requestId, intent, args }` (§6.6), only intents its manifest declares |

- **SDK** (`otomo-block.js`, inlined): `otomo.ready()`, `otomo.on('init'|'data'|'theme'|'visibility', fn)`, `otomo.data`, `otomo.asset(path) → Promise<blobUrl>`, `otomo.storage.get/set`, `otomo.intent(name, args) → Promise`, `otomo.resize(height)`, and CSS variables `--otomo-*` set from the theme tokens. The SDK source is in `web/src/lib/home/sdk/`, built into the server, and published in `docs/guides/home-designs.md` for authors who want to test blocks outside otomo.

## 6. Behavior

### 6.1 Rendering the home page

1. The SPA reads the `home` preference (and `phoneDesignId` below 640 px). Missing, unknown or `?safe`: `otomo/otomo#room`.
2. It loads the design's pack version, its theme, and the catalog once per session; packs are cached by version.
3. The **home surface** gets the theme: tokens as CSS variables on the surface element (and app-wide when §6.7 applies), the background, `@font-face` rules for pack fonts, and the scoped CSS (§8.1). Surface styles: `contain: layout paint style; isolation: isolate; overflow: auto`, so nothing from a design is drawn outside it, including `position: fixed`.
4. **Grid**: a CSS grid with the design's columns, row height and gap, each block in its cell. Below 640 px with `phone: "stack"`, one column in `y`, `x` order with each block's natural height (at least `h × rowHeight / 2`).
5. **Template**: liquidjs renders with the home data and the design options; DOMPurify sanitizes the output with the allow-list (§8.2); the host replaces `<otomo-block>` and `<otomo-link>` elements with mounted components. Data changes re-render the template at most 4 times a second with a keyed DOM morph (`idiomorph`, a new dependency), so mounted blocks, focus and scroll positions survive; blocks keyed by `id` attribute or by position and type.
6. Errors: a template that throws, a theme that fails to load, or a script block that crashes shows inline errors in the editor and, for viewers, falls back to safe mode with a banner "This home design could not be shown: <reason>. [Edit] [Use Room]". A single failing block shows an error frame, the rest renders.

### 6.2 The built-in pack

`otomo/otomo` ships the default theme (the current light and dark tokens) and these designs, all original:
- **Room** (default): the room block followed by the board block (grid). This is today's home page; nothing changes for existing users, and `update_layout` keeps working on the board.
- **Mission control** (grid, dark compact theme): agents, screens, delegations, inbox and usage at once, for large or wall displays.
- **Kanban** (template): threads in columns Needs you · Working · Waiting · Done, agent avatars on the cards.
- **Terminal** (template, monospace theme): a text UI with ASCII boxes, `>` prompt as the composer, status as `[RUN]`/`[IDLE]`.
- **Synthwave** (template, theme with background art and a script block that draws the grid horizon).
- **Pixel party** (template): the example of §5.5 with a pixel theme and a pixel font (OFL).
- **Realm** (template, dark oak and gold theme, app-wide): a game HUD (resources, party frames, quest board, ravens, clock tower, library, scrying mirrors with the `screen` block of each agent with a computer, chronicle, composer) around the script block `realm-map`, an isometric floating isle where each agent is a hero whose place says what it does: the forge (running), the library (running, with a knowledge base), the artificers' hall and its mirrors (running, with a computer), the rookery with ravens to the delegate (delegating), the quest board (waiting for the user), the shrine (failed), the inn (disabled) and the campfire, market, dock and fields (idle, roaming). Buildings show the rest: tomes per knowledge base, notes per inbox item, the clock tower's time and its bell before a job, coins for today's spend, day and night from the clock. Hover explains, a click navigates.

- **Doodle** (template, light paper-and-marker theme with the handwriting font Gochi Hand, OFL): a doodle wall with a sideways row of hand-drawn desks; each agent is a little creature with its avatar as the head, typing at a scribbled monitor that shows its status, task and latest thread, with a mood (busy, thinking, needs you, error, napping) as a highlighter color, a bubble and an animation, and a pastel card color that stays the same per agent.

They are written in the pack format with the same tools users have, are covered by the validation tests, and serve as examples for agents and in the guide.

### 6.3 Validation (server)

`PUT …/files`, `validate`, imports and the agent tools run the same `HomePackValidator`:
- Manifest against `otomo.pack/v1`; every listed file exists; no files outside the layout of §4.1 (others are warnings and are dropped on import); paths are relative, normalized, without `..`.
- Themes, designs and block manifests against their JSON Schemas (`Otomo.Server/Home/Schemas/`); references resolve (same pack, dependencies, `otomo/otomo`), else `dependency_missing`.
- Grid: no overlaps, inside 12 columns, unique IDs, options against each block's option schema.
- Templates: Fluid parses them; Liquid only in text and attribute values; render against the caller's current home data (errors such as unknown filters are reported with line and column); the sanitizer runs over the source and every element or attribute it removes is a warning in `removed[]` with its line.
- CSS: parsed and sanitized (§8.1); removed rules and declarations are warnings.
- Contrast: `foreground`/`background`, `surface-foreground`/`surface`, `primary-foreground`/`primary`, `muted-foreground`/`background` below 4.5:1 are warnings, and errors for a theme with `appWide: true`.
- Sizes and counts (§4.4, §8.3).
Errors carry `{ path, line?, column?, code, message }` so an agent can fix them.

### 6.4 Editing (user)

**Settings → Home** (new section after Appearance) and "Customize" on the home page:
- **Designs**: cards with preview image (or a live thumbnail), pack, author; "Use" (this device class or both), "Preview" (renders it without activating), "Customize" (clone to the local pack and open the editor), "Export", "Delete" for local designs.
- **Grid editor** (on the home page, like spec 20's Arrange): drag to move, drag the corner to resize, snapping to cells; block picker with search and previews; block settings dialog generated from the option schema; per-block frame and class; Undo/Redo; "Save" writes a new pack version with a change note; phone preview toggle.
- **Theme editor**: token list with color pickers and live contrast badges, fonts from the pack or built-ins, background image upload (to `assets/`), "Apply to the whole app" when the theme qualifies (§6.7).
- **Code editor** for templates, CSS and JSON (CodeMirror 6, a new dependency loaded on demand): side-by-side live preview with sample data or live data, the validation panel with errors and removed elements jumping to lines, file tree of the local pack, asset upload.
- **History**: the pack's versions with change notes and authors (agents by avatar); "Preview" and "Restore" per version.
- **Packs** tab: installed packs, "Check for updates", "Update" (dry run first), "Uninstall"; "Import pack…" (file or URL, with the preview of §6.9).

### 6.5 Kiosk mode

`/?kiosk` (or "Open as display" in Settings → Home) renders the design full-screen without the rail and without the browser's chrome when the platform allows (`requestFullscreen`; the desktop apps through `NativeBridge.setFullscreen`). The connection indicator and the count of pending input requests stay as a small overlay in a corner; `Esc` leaves kiosk mode. Kiosk mode is per tab and is never set by a design or an agent.

### 6.6 Intents and links

| Intent | Args | What happens |
|---|---|---|
| `navigate` | `to`: `agent`, `agent.chat`, `agent.computer`, `agent.profile`, `thread`, `artifact`, `inbox`, `library`, `jobs`, `job`, `knowledge`, `knowledgeBase`, `settings`, plus their IDs | Goes to the route at once. Only these route names, never a raw path. |
| `compose` | `agent?`, `text` (≤ 4,000 chars), `guests?[]` | Opens the composer (in the page or a sheet) with the text; nothing is sent until the user presses Send. |
| `openUrl` | `url` (`https:` only) | A host dialog shows the full URL and its domain: "Open link?" [Open] [Cancel]. Opens in a new tab with `noopener,noreferrer`. |
| `copy` | `text` (≤ 10,000 chars) | Copies to the clipboard after a host toast with "Copy" (clipboard access needs a host gesture). |
| `notify` | `text` (≤ 200 chars) | A toast labelled with the block's title. At most one per 10 s per block. |

`<otomo-link to="…">` in templates is `navigate`, `<otomo-link href="https://…">` is `openUrl`. Plain `<a href>` is allowed only with `https:` and gets the same dialog. There is no intent that sends a message, answers an approval, starts a job or changes data: a design can lead the user there, never act for them (D70). Inside the home surface, Approve/Deny in the `room` and `inbox` blocks open the unthemed spec 15 approval dialog outside the surface (one more click than today) whenever the active theme has surface CSS or the design is a template, so a design cannot restyle or cover the controls that approve tool calls.

### 6.7 App-wide themes

`appearance.appTheme` applies a theme's **tokens** to the whole SPA (rail, chat, settings, dialogs), never its CSS or background. Only themes with `appWide: true` that pass the contrast checks qualify; the theme editor shows why one does not. Status and risk colors keep the checked defaults unless the theme sets them and they pass contrast. Native apps get the tokens through the existing appearance path (status bar color from `background`). Safe mode ignores it.

### 6.8 Screens of agent computers

- `screen` blocks in `live` mode use the spec 10 screen stream, view-only (no input; "Take over" opens the agent's computer page). At most 4 live screens at once per tab; more switch to `snapshot`. Live screens pause when the tab is hidden or the block scrolls out of view.
- `snapshot` mode polls `GET /api/agents/{id}/computer/snapshot` at the block's interval (default 15 s), only while visible.
- Neither mode starts a sandbox or keeps one awake: the home page is passive (spec 09 §6 reaper). A sleeping computer shows "Asleep" with the last snapshot, dimmed, if one is cached in the tab.
- Script blocks never receive screen images (no scope for them in `homeApi` 1).

### 6.9 Sharing: export, import, URLs and galleries

- **Export**: a zip of the pack (`<author>-<name>-<version>.otomo-pack.zip`). Exporting from the local pack asks for name, title, author ID, version and license, rewrites references from `local/local#x` to the new key, and includes the chosen designs with the themes, script blocks and assets they use.
- **Import** always shows a preview first (dry run): title, author, version, items with previews, the data scopes and intents of its script blocks in plain words ("Agent radar can see: your agents and their status, delegations. It can ask to: open pages, fill in the composer."), dependencies found and missing, and "replaces version 1.1.0" for an update. Installing an older version than installed needs "Downgrade". Two packs cannot share a key.
- **URL import** (`import-url`): `https` URLs of a zip, or `https://github.com/<owner>/<repo>` (the latest release's asset ending in `.otomo-pack.zip`, else the default branch's archive with `pack.json` at the root or in one top folder). The source is kept for **updates**: "Check for updates" re-reads it and compares the manifest version.
- **Gallery index** (`otomo.gallery/v1`):

```jsonc
{
  "schema": "otomo.gallery/v1",
  "title": "Community packs",
  "packs": [{
    "key": "nor0x/synthwave", "title": "Synthwave", "version": "1.2.0", "description": "…",
    "author": { "id": "nor0x", "name": "…", "url": "…" }, "tags": ["dark", "retro"],
    "homeApi": 1, "url": "https://…/synthwave-1.2.0.otomo-pack.zip", "sha256": "…",
    "previews": ["https://…/command-center.webp"], "designs": ["Command center"], "blocks": ["Agent radar"],
    "updatedAt": "2026-12-01T00:00:00Z"
  }]
}
```

  The Gallery tab lists the entries of the configured indexes with their previews (images loaded by the server and served through `GET /api/home/gallery/previews/{hash}`, so the browser never contacts the gallery host); "Install" is a URL import with the entry's `sha256`, which must match. A community index is a Git repository with this file and a review process; it is not part of otomo (§11).
- **Workspace package** (spec 20 §6.5): the local pack and the installed packs (as their zips) travel in `home/`, and the `home` preference with the user's other preferences. Installed packs import as installed; their source is kept.
- **Sharing a link**: a design reference such as `nor0x/synthwave#command-center` plus its pack URL is enough for another user or an agent to install and use it (`install_home_pack` then `set_home_design`).

### 6.10 Agent tools

Workspace-control tools (spec 17 §5.3, `ToolSource.Workspace`), offered to agents with `WorkspaceControl.Enabled` and to users on `/mcp`. Approval rules follow D71.

| Tool | Arguments | Approval | Result |
|---|---|---|---|
| `get_home` | — | none (read) | active designs (home and phone), designs and themes by pack, the catalog summary (block names and one line each, scopes, intents), limits, and "Load the skill `home-design` for the format" |
| `read_home_files` | `pack?` (default local), `paths[]` or `design` | none | file contents (text) and the file list with sizes |
| `validate_home_files` | `files: { path: content \| null }` | none | `{ valid, errors, warnings, removed }` as §6.3, against the local pack with these changes |
| `write_home_files` | `files`, `changeNote` | none while no changed file belongs to the active design or its theme (D71); otherwise approval with preview | new version number, warnings; validation errors as a tool error |
| `edit_home_file` | `path`, `edits: [{ oldText, newText }]`, `changeNote` | as `write_home_files` | as `write_home_files`; each `oldText` must occur once |
| `upload_home_asset` | `path` (under `assets/`), `fileId` (a sandbox or artifact file, spec 14) | as `write_home_files` | asset path |
| `set_home_design` | `design` (ref), `device?` (`all`/`phone`) | always | the new `home` preference |
| `install_home_pack` | `url`, `sha256?` | always; the card shows the import preview | the pack key and its designs |

- **Approval preview** (D34, kind `homeDesign`): the card renders the design before and after side by side in two scaled, non-interactive home surfaces with live data, with the changed files and their diff behind a disclosure; for `install_home_pack`, the import preview.
- Agents never see the `appearance.appTheme` switch, cannot delete packs, cannot enter kiosk mode, and cannot write installed or built-in packs (they clone with `write_home_files` into the local pack by reading the files first; the `home-design` skill explains this).
- **Skill `home-design`** (built-in, spec 12): when to use which layout kind; the file layout; the theme tokens; the block catalog with options; the home data model; template rules (Liquid only in text and attribute values, the allow-list, `style` with custom properties); the block protocol with a complete minimal script block; design guidance (contrast, reduced motion, phone layout, performance budgets, no copyrighted names, characters or art); a workflow: read → write a draft → validate → fix → ask the user to look (preview link `/?preview=<ref>`) → `set_home_design` when the user agrees. Its examples are the built-in designs.

## 7. UI

- **Home page**: the active design in the home surface. A small "Customize" button (pencil, top right, hidden in kiosk mode) opens a menu: Arrange (grid designs), Edit code (template designs, local pack), Change design, Theme, Open as display. Designs of other packs show "Customize" which clones first ("This design is from Synthwave by nor0x. Make your own copy to change it.").
- **Preview**: `/?preview=<ref>[&version=n]` renders any design with a bar "Previewing <title> [Use this design] [Edit] [Close]"; agents link users here.
- **Settings → Home**: Designs, Themes, Packs, Gallery (when indexes exist) tabs (§6.4). Settings → Appearance gains "Theme" (default or an app-wide theme) next to theme mode and accent; picking a theme disables the accent picker with a note.
- **Command palette**: "Change home design…", "Safe mode", "Open home as display".
- **Approval card** for `homeDesign` previews (§6.10).
- Accessibility: built-in blocks keep their roles and labels under any theme; designs get the axe check in the editor's validation panel (contrast of rendered text, missing `alt`), shown as warnings. Reduced motion (OS setting or `appearance.avatarMotion: still`) adds `animation: none !important; transition: none !important` inside the surface and sends `reducedMotion` to script blocks.
- All UI strings through `t()`; design content is the author's and is not translated.

## 8. Configuration & security

Designs are untrusted content (D16): they may come from the internet or from an agent that read a malicious page. The model (D70):

### 8.1 CSS

- Tokenized and rebuilt by the server (`HomeCss`, see §9.1), never passed through as text. Removed: `@import`, `@namespace`, `@charset`, `@font-face` (fonts only through theme tokens), `url()` except `asset:` paths (rewritten to `/api/home/assets/{sha256}`; native apps load them per D60), `expression()`, `-moz-binding`, `behavior`, `image-set` with external URLs, `element()`, `src()`, escapes outside strings, every at-rule other than `@media`, `@supports`, `@container`, `@layer`, `@starting-style` and `@keyframes`, and selectors that reach outside the surface (`~` or `+` after the surface).
- Scoping: every selector is prefixed with `[data-home-surface]`; `:root`, `html` and `body` map to the surface itself. `@keyframes` names and the names in `animation` get the prefix `home-`. The client applies the server's sanitized CSS only.
- `position: fixed` and `z-index` are allowed: `contain: paint` and `isolation: isolate` keep them inside the surface (§6.1). Pointer-event and opacity tricks cannot reach the rail or dialogs, which are outside it; approval controls leave the surface (§6.6).

### 8.2 HTML in templates

- One allow-list (`src/Otomo.Server/Home/Catalog/template-allowlist.json`, also bundled in the SPA) drives the server's check (`HomeTemplate`, with `AngleSharp`) and DOMPurify in the client: structural and text elements (`div`, `span`, `section`, `header`, `footer`, `main`, `nav`, `aside`, `article`, `h1`–`h6`, `p`, `ul`, `ol`, `li`, `dl`, `dt`, `dd`, `table` elements, `figure`, `figcaption`, `blockquote`, `pre`, `code`, `kbd`, `samp`, `small`, `strong`, `em`, `b`, `i`, `u`, `s`, `mark`, `sub`, `sup`, `br`, `hr`, `time`, `abbr`, `details`, `summary`, `progress`, `meter`, `img`, `picture`, `source` (`asset:` only), a safe SVG subset without `foreignObject`, `use` to external documents, `animate` on `href`, or event attributes), `a` (`https:` only, §6.6), `otomo-block`, `otomo-link`.
- Attributes: `class`, `id` (prefixed per surface to avoid clashes with the app), `style` (sanitized as CSS), `title`, `role`, `aria-*`, `data-*`, `alt`, `width`, `height`, `datetime`, `value`, `max`, `min`, `open`, `colspan`, `rowspan`, `src` and `srcset` (`asset:` only), and the options of `otomo-block`. No `on*`, no `form`, `input`, `button`, `iframe`, `object`, `embed`, `script`, `style` elements, `meta`, `link`, `base`, `template` or `slot`.
- Liquid output is HTML-escaped; the rendered DOM is sanitized again in the browser before it is inserted.

### 8.3 Assets

Images (`png`, `jpeg`, `webp`, `gif`, `avif`, `svg`) and fonts (`woff2`) only, detected by content, ≤ 5 MB each; ≤ 25 MB per pack (unpacked), ≤ 2,000 files. SVG assets are served with the passive-content CSP and used only through `<img>` or CSS, where they cannot run scripts.

### 8.4 Downloads

`import-url`, gallery indexes and preview images use the server's outgoing HTTP client with the SSRF guard of `web_fetch` (spec 06: `https` only, no private, loopback or link-local addresses after DNS resolution, redirects re-checked), a 30 s timeout and the size limit. Zips are read with path checks (no absolute paths, no `..`, no links) and a ratio limit against zip bombs. The server never runs or renders anything it downloads.

### 8.5 Script blocks

Their sandbox (§5.6) gives them no cookies, no storage of the app's origin, no network, no popups and no navigation. What they can learn is the scopes their manifest declares, shown before install; what they can cause is the intents of §6.6, of which only `navigate` acts without a dialog. Residual risks, documented in `docs/security.md`: a block can render misleading content inside its own frame, and can spend CPU (a frame that blocks the main thread for more than 2 s, measured by the host's long-task observer, is unloaded with an error frame and "Reload block").

### 8.6 Agents

Writing designs is workspace control: only agents with `WorkspaceControl.Enabled`. What reaches the user's screen without approval is limited to drafts the user opens on purpose, rendered under the same sanitizing (D71). Everything else asks.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| HD-01 ✅ | This spec, D70–D72, glossary section, README row, cross-references from specs 17 and 20 | Docs merged |
| HD-02 ✅ | Pack storage: `HomePack`, `HomePackVersion`, migrations for both providers, the built-in pack from embedded files, the local pack on first use, manifest and item JSON Schemas, the read, write, version, restore, clone and delete endpoints of §5.1, `home.pack.updated`, retention; OpenAPI and client regenerated | Integration tests: write → new version, `If-Match` conflict, restore, clone copies theme and blocks, built-in and installed packs read-only, delete falls back the preference; `./scripts/ef.sh check` clean |
| HD-03 ✅ | `HomePackValidator`: schemas, references, grid rules, Fluid parse and render, the shared allow-list with `AngleSharp`, CSS sanitizing and scoping, contrast, sizes; `validate` endpoint | Unit tests with valid and invalid fixtures per rule (each removed element and CSS construct of §8.1–8.2 has a fixture); errors carry path, line and column |
| HD-04 ✅ | Home data: `HomeDataDto`, `GET /api/home/data` with scopes, `GET /api/home/catalog`, the computer snapshot endpoint (sandboxd `GET /v1/screen/snapshot`) | Integration tests: scopes, no secret fields (a test walks the DTO), snapshot does not wake a suspended sandbox |
| HD-05 ✅ | SPA host: the `home` preference, the home surface with tokens, background, fonts and scoped CSS, the grid renderer with phone stack, safe mode, the error fallback, `?preview`; the Room design reproducing today's home with the `room` and `board` blocks | Component tests; Playwright: the existing home and board tests pass unchanged on Room; a design's `position: fixed` element stays inside the surface; `?safe` ignores a broken design |
| HD-06 ✅ | Built-in blocks of §5.4 (the spec 20 widgets wrapped, plus `agents`, `agent`, `agent-avatar`, `greeting`, `composer`, `prompts`, `thread`, `threads` with kanban, `screen` with budget and visibility, `delegations`, `knowledge-base`, `clock`, `image`, `link`) and the live home data client | Component test per block; Playwright with the fake provider: a running agent appears in `agents` and `delegations`; a fifth live screen falls back to snapshots |
| HD-07 ✅ | Template mode: liquidjs with the filters, the client sanitizer with the shared allow-list, `<otomo-block>`/`<otomo-link>` mounting, morphing re-render, intents and the external-link dialog, the approval rule of §6.6 | Conformance fixtures rendered by Fluid and liquidjs give the same HTML; Playwright: a template with `<script>`, `onclick` and `javascript:` renders without them; Approve in a templated room opens the unthemed dialog; a block survives a data update with its state |
| HD-08 ✅ | Script blocks: frame endpoint with inlining and CSP, the SDK, the host side of the protocol, scopes, intents, assets, storage, the long-task guard | Playwright: a fixture block receives only its declared scopes, `fetch` fails inside it, an undeclared intent is refused, `compose` only prefills; works in the browser and in the Linux desktop app headless test |
| HD-09 ✅ | Editors: Settings → Home (designs, themes, packs), grid editor, theme editor with contrast, code editor with live preview and validation panel, history with restore, clone to customize, kiosk mode | Playwright: customize Room → move and resize a block → save → reload shows it; restore version 1; theme editor blocks "whole app" below 4.5:1 |
| HD-10 ✅ | Sharing: export (with local-pack rewrite), import with dry-run preview, URL and GitHub import with SSRF guard, updates, uninstall, workspace package integration | Integration tests: export → import on a fresh server round trip; zip with `..` refused; private address refused; checksum mismatch refused; workspace export carries packs and the preference |
| HD-11 ✅ | Agent tools of §6.10 with D71's approval rule, the `homeDesign` approval preview, the `home-design` skill | Tests with the fake provider: a draft write needs no approval, a write to the active design and `set_home_design` ask, invalid files return a tool error with paths, an agent cannot write an installed pack |
| HD-12 ✅ | App-wide themes (`appearance.appTheme`), Settings → Appearance, native status bar color | Playwright: an app-wide theme recolors the chat; a theme failing contrast is not offered |
| HD-13 ✅ | Gallery: `Otomo:Home:GalleryIndexes`, index reading and caching, preview proxy, the Gallery tab with install | Integration test against a fixture index; the browser makes no request to the index host (Playwright network log) |
| HD-14 ✅ | Built-in designs of §6.2, preview images, `docs/guides/home-designs.md` (format, examples, SDK, sharing), `docs/security.md` | Every built-in design validates with no errors or warnings; axe passes on each in light and dark where `scheme` allows; Playwright screenshot per design for review |

### 9.1 Implementation notes

Clarifications made while implementing spec 26. None changes the behavior above unless it names a decision.

- **Pack storage (HD-02).** Code in `src/Otomo.Server/Home/`. Every file of a version is a `FileObject` (origin `HomePack`), so the blob garbage collector keeps its blob; a file whose content did not change keeps its `FileObject` in the next version. `HomePackFile` carries the SHA-256, and files are read from the blob store by it. Retention removes versions older than the last 50 and the `FileObject`s only they used, in the same save; deleting a pack removes all of its `FileObject`s. The built-in pack has the well-known ID `01900000-0000-7000-8000-000000000401`, version 1 and stamp 0, and is read from `Home/BuiltIn/` in the assembly. For HD-02 it holds the default theme (empty tokens: the SPA's own) and the Room design; HD-14 adds the other built-in designs.
- **The local pack's manifest** follows its files: `pack.json` is made from `themes/*.json`, `designs/*.json` and `blocks/*/block.json` (titles from the items, previews from `previews/<design>.*`) on every save, and writing `pack.json` is `422 managed_file`. Its key is `local/local`, version `0.0.0`; export (HD-10) gives it a real name and version. The local pack is created with an empty first version ("Created") by the first request that needs it (the pack list, a clone, a write).
- **Writes.** `PUT …/files` takes `{ files: { path: string | { base64 } | null }, changeNote? }` and needs `If-Match`; a path outside §4.1 is an error (not a warning, which only imports drop). Errors are `422 invalid_pack` with `errors` as every validation problem has them (messages by path, here `file#pointer`), plus `issues` (the errors with `code`, `line`, `column`) and `warnings`. Read-only packs (built-in, installed) answer `409 pack_read_only` to writes, restores and, for the built-in and local pack, deletes. `GET …/files/…` answers `403 not_served` for `.html`, sends `nosniff` and the passive-content CSP, and caches numbered versions as immutable.
- **Checks in HD-02.** `HomePackValidator` checks paths and sizes (§4.4, §8.3), UTF-8 text, the manifest and every item against the schemas in `Home/Schemas/`, `homeApi` (`newer_home_api`), that item files sit at `themes/<name>.json`, `designs/<name>.json` or `blocks/<name>/block.json`, the files items name (theme CSS, background and font assets, template and CSS, block entry, previews), unique block IDs, `x + w ≤ 12`, and references to the same pack and the built-in pack; a reference to another pack that the manifest does not list in `dependencies` is a warning. HD-03 adds overlap, option schemas, templates, CSS, contrast and references to installed packs, and the `validate` endpoint (below).
- **Clone.** Copies the design under its name (or `newName`; a taken `newName` is `409 name_taken`, a taken default gets `-2`, `-3`, …), its template and CSS as `designs/<new>.liquid|css`, its preview, and from its own pack the theme and the script blocks it uses (also `script:` references in the template); a local item with the same content is reused, another one with the same name gets a suffix. Assets named by the copied files (`assets/…`, with or without `asset:`) are copied; one whose path holds different content locally moves to `assets/<author>-<pack>/…` and the copied files follow. References to other packs stay full references. The result is one new local version with the note "Copied <ref>".
- **Install (internal).** `HomePackService.InstallAsync` stores a validated file set as an installed pack, or as a new version of the installed pack with the same key (`reserved_key` for `local/local` and `otomo/otomo`); HD-10 puts the import endpoints in front of it.
- **Delete.** Deleting an installed pack sets `designId`/`phoneDesignId` of every `home` preference that pointed into it to `null` and publishes `preferences.updated { key: "home" }`; `home.pack.updated` then carries `version: null, deleted: true`.
- **Validator (HD-03).** `HomePackValidator.ValidateAsync` runs the checks of HD-02 and:
  - **Grid**: blocks may not overlap (a block of height `auto` counts as one row); built-in block types come from `Home/Catalog/blocks.json` (the §5.4 blocks with their option schemas and data needs, which HD-04 serves in the catalog), an unknown type is `unknown_block`, options are checked against the block's schema (`invalid_options` at the option's pointer); a script block's options are checked against the `options` schema of its `block.json` (an unusable schema is `invalid_schema`), and `minSize` (`too_small`).
  - **References** to other packs are checked against the stored packs: an installed pack without the item is `item_not_found`; a pack that is not installed is a `dependency_missing` warning, and so is an installed one that a shared pack (not the local pack) does not list in `dependencies`.
  - **Templates** (`HomeTemplate`): tags other than those of §5.5 are `liquid_tag`, filters other than the catalog's are `liquid_filter`; Fluid parses (`liquid_syntax` with line and column) and renders with strict filters against home data with `options` from the design (`liquid_render`). Until HD-04 brings live home data, the server renders against `Home/Catalog/sample-data.json`, which covers every scope of §5.3. Liquid in a tag name, an attribute name or a `<style>` element is `liquid_in_markup`. `<otomo-block>` needs a known `type` (attributes it does not know are `unknown_option` warnings; a type from Liquid is a `dynamic_block` warning), `<otomo-link>` a known `to` or an `href`, and `asset:` URLs must name pack files.
  - **What sanitizing removes** goes into `removed[]` with path, line and column: elements and attributes outside the allow-list (`html_removed`), and CSS from theme and design `.css` files and `style` attributes (`css_removed`). Removals never block a save; the write result carries them too.
  - **The server's HTML and CSS handling** uses `AngleSharp` (for source positions) and its own CSS tokenizer (`HomeCss`) instead of `HtmlSanitizer` and `AngleSharp.Css`: those re-serialize CSS and drop what they do not know (nesting, `@container`, `color-mix()`, `oklch()`), and do not report where they removed something. The rules are those of §8.1–8.2.
  - **Tokens** must be single CSS values the sanitizer keeps as they are (no `;`, `{`, `}`, `<`, `>`, no `url()` other than `asset:`), else `invalid_token`.
  - **Contrast** (`HomeContrast`) understands hex, `rgb()`, `hsl()`, `oklch()`, `oklab()`, common color names and `var(--token)`; tokens the theme leaves out take the defaults of `web/src/routes/layout.css`, and a pair of two unchanged defaults is not checked. A value it cannot read is `contrast_unchecked` (an error for app-wide themes, like `contrast`).
  - **`POST …/validate`** takes the body of `PUT …/files` and works on every pack (no `If-Match`); with no files it checks the pack as it is. It answers `200 { valid, errors, warnings, removed }`.
- **Home data (HD-04).** `HomeDataService` builds `HomeDataDto` (`Home/HomeData.cs`) from what otomo records; `?scopes=` takes a comma list and an unknown scope is `400 invalid_scope`.
  - `user`: the display name; `partOfDay` in the workspace's time zone (night is 0–5 h, where the greeting says good evening like the room); `greeting` without the name, as the SPA's `room.greeting.*` strings; `locale` is `en` and `timeZone` the workspace's zone, because otomo has no per-user locale or zone yet.
  - `agents`: in the user's rail order (`layout.rail.agentIds`, the rest by creation); `group` ports the room's `groupOf`; `activitySince` is the start of the oldest active run; `screen` is `live` while the sandbox runs with a headful browser (the only display), `asleep` while it is suspended or stopped, `none` otherwise; `stats` are for the workspace's local day.
  - `threads.recent` are top-level threads (delegation and mention threads belong to their parent); `state` comes from their runs. `lastMessagePreview` is null: the thread list shows no message text today.
  - `delegations` are child runs started by `delegate_to_agent` (`id` is the child run), active or from the last 24 h; `mode` and `task` come from the parent's tool call that names the child agent.
  - Not recorded, so null: `artifacts.*.thumbnailUrl`, `knowledge.bases[].entities`. `usage` counts input plus output tokens in USD.
- **Catalog (HD-04).** `GET /api/home/catalog` serves `Home/Catalog/`: `blocks.json`, `tokens.json` (token names and kinds, built-in font names), the Liquid tags and filters, the scopes, the JSON Schema of `HomeDataDto` and the allow-list. The validator warns about unknown token names (`unknown_token`) and checks lengths (`px`, `rem`, `em`) and fonts (`asset:` `woff2` or a built-in name). `tokens.json` is the source; the SPA's `tokens.ts` (HD-05) is checked against it.
- **Snapshots (HD-04).** sandboxd's `GET /v1/screen/snapshot?width=` grabs one frame with `ffmpeg -f x11grab -frames:v 1`, scaled to at most 640 px; without a display it answers `display_unavailable` or `display_not_running`. `SandboxdClient` treats it like health checks, so it never counts as activity. The server uses only an already live session (`SandboxManager.TryGetLiveSession`) and answers `404 no_screen` otherwise.
- **The SPA host (HD-05).** `GET /api/home/designs/resolve` gives the client a design as the surface applies it, so the client never reads a pack's CSS file: tokens per scheme (a `both` theme's shared tokens merged under `light` and `dark`), `asset:` fonts as families `home-font-<hash>` with their asset URLs, the background with its image as an asset URL, the template source, and the sanitized, scoped CSS of the theme and the design. Token values are checked again (one value, no `url()`, no quotes or braces).
  - Code in `web/src/lib/home/` (choosing, parsing and placing designs, tokens, assets, safe mode, the `home` preference, the room data) and `web/src/lib/components/home-surface/` (surface, grid, block host, the `room` and `board` blocks).
  - Tokens become custom properties on the surface (`--<name>`; fonts `--home-font-body|heading|mono`, `shadow` `--home-shadow`). A theme with one scheme sets `data-home-scheme`, which `layout.css` gives that scheme's defaults, so the tokens it leaves out fit it whatever the app's mode; a `both` theme follows the app's mode.
  - Room's layout is also built into the client (`roomLayout`): Room, safe mode and the fallback make no request for a design, so a broken pack or server answer cannot break them. Room's gap is 32 px, the spacing of the home page before designs.
  - Grid rows are `minmax(rowHeight, auto)`: a block with a number of rows is exactly that tall and scrolls inside; a block with `h: "auto"` takes its natural height and grows its row.
  - Native apps load assets as `blob:` URLs with the bearer token (D60): the surface fetches the asset URLs in the CSS, background and fonts and replaces them before applying them.
  - Until HD-07 a template design falls back to Room with the banner; until HD-09 the banner offers "Use Room" (no editor yet). Blocks this client does not render yet show "not available" in their frame. Safe mode for the tab lives in session storage.
- **Built-in blocks (HD-06).** Code in `web/src/lib/components/home-surface/blocks/`, registered in `blocks.ts`; `web/src/lib/home/data.svelte.ts` is the live home data client.
  - The page creates one `HomeDataClient` and gives it to the blocks through context. A block asks for its scopes with `useHomeData([...])` (counted per scope, released on destroy); the client loads new scopes, refetches a scope at most every 2 s when hub events touch it (`agent.*`, `run.status`, `sandbox.status`, `inputRequest.*`, `thread.updated`, `job.run`, `artifact.*`, `knowledge.document`), applies `agent.status` in place, ticks `now` every minute and refetches everything in use after a resync.
  - Blocks that wrap spec 20 widgets and the room's parts (`inbox`, `running-now`, `upcoming-jobs`, `composer`, `quick-prompt`) use the room data, so the board, Room and grid designs share one set of queries. A block whose reference is not found (agent, thread, base, image, route) shows a quiet note in its frame; it never fails the design.
  - Agent references take an ID or `@slug`. `link` and the intents (§6.6) take route names only (`routeFor` in `web/src/lib/home/intents.ts`); `prompts` puts `/<name> ` into the composer of a new thread (`setComposeDraft`, which the chat takes on mount and puts in the composer, above a draft the user typed there (spec 19 §9.1, Drafts); it never sends).
  - `knowledge-base` opens `/knowledge/{id}/search?q=…`; the search tab runs a `q` it is opened with.
  - `screen` streams through `GET /ws/agents/{id}/computer/screen`, a view-only relay of sandboxd's `v1/screen?watch=1`: it uses only a sandbox that already runs (else `404 no_screen`), takes no input and no driver lease, and, like `v1/screen/snapshot`, does not count as activity, so it never wakes a sandbox or keeps one awake. The budget of 4 live screens is per tab (`screen-budget.svelte.ts`): a screen past it polls snapshots and takes a slot when one frees up. Streams and polling stop while the block is out of view or the tab is hidden.
  - `GET /api/home/designs/resolve` also answers `assets` (pack path → asset URL), which `image` uses for `src: "asset:assets/…"`.
  - `delegations` draws the agents involved on a circle with a line per delegation (dashed and moving while active).
- **Template mode (HD-07).** `web/src/lib/home/template.ts` (liquidjs), `sanitize.ts` (DOMPurify), `css.ts` (`style` values), `template-dom.ts` (links and block keys) and `components/home-surface/home-template.svelte`.
  - liquidjs runs with `outputEscape: "escape"`, strict filters, lenient variables, `ownPropertyOnly` and greedy whitespace control, like Fluid. Tags outside §5.5 fail to parse and filters outside the catalog are removed. Because every output is escaped, `escape` and `escape_once` leave escaping to the output step (Fluid does not escape their result twice either). `relative_time` and `status_label` use the user's locale in the SPA and stand-ins on the server.
  - **Conformance**: `web/src/lib/home/conformance/` holds templates, home data and options; `HomeTemplateConformanceTests` (Fluid, through `HomeTemplate.RenderAsync`) and `template-conformance.svelte.spec.ts` (liquidjs) render each, parse the output as HTML, serialize it again and compare it with the same `<name>.html`. `OTOMO_UPDATE_FIXTURES=1` writes the expected files from Fluid.
  - The SPA reads the allow-list from the catalog (`GET /api/home/catalog`, loaded once when a template is shown) instead of bundling the file, so the server's file stays the one source. The data scopes a template loads come from its variables (`globalVariableSegments`), plus `agents` for the `agent` filter.
  - The sanitizer is its own DOMPurify instance. It enforces the per-element attributes, drops every `on*` attribute, allows `https:` in `a/href` and `<otomo-link href>`, maps `asset:` sources to the design's asset URLs (a file the pack lacks is dropped), and cleans `style` values with the rules of §8.1 (only `asset:` URLs, no `expression()`, `src()`, `element()`, `paint()`, no escapes outside strings, no `javascript:`, keyframe names prefixed `home-`). This matters for values bound from data, which the server cannot see.
  - `<otomo-link>` becomes an `<a>`: `to` with `agent` (an ID or `@slug`) and, for `thread`, `artifact`, `job` and `knowledgeBase`, the ID in an attribute named `thread`, `artifact`, `job` or `base`. A link whose route cannot be built has no `href`. `href="https://…"` links and plain `https:` `<a>` links open the host's "Open link?" dialog.
  - `<otomo-block>` attributes become options: numbers, `true`/`false` and JSON arrays or objects are parsed, and the list options (`groups`, `agents`, `show`, `actions`, `prompts`) also take `a, b`. `frame` defaults to `card`. Blocks are keyed by `id`, else by type and position among blocks of that type; the morph never touches a mounted block's children and updates its props when its attributes change.
  - `GET /api/home/designs/resolve` also answers the design's `options` (the values for a template's `options`).
  - The approval rule applies when the design is a template or its theme or design has CSS: Approve and Deny in the `room` block open the spec 15 card in a dialog outside the surface. The `inbox` block only links to the inbox, so it has no approval controls.
- **Script blocks (HD-08).** `HomeScriptBlocks.cs` (server), `web/src/lib/home/sdk/otomo-block.js` (the SDK), `components/home-surface/blocks/script-block.svelte` (the host side) and `long-tasks.ts`.
  - `GET /api/home/designs/resolve` also answers `scriptBlocks`: every `script:` type the grid or the template uses, by the type as written, with the manifest's title, `data`, `intents`, `storage` and `background`, the frame URL and the block pack's `assets/` URLs. A type whose pack or block is missing is left out; the block shows "not found" and the rest of the design renders.
  - The frame document is `GET /api/home/blocks/{packId}/{version}/{name}/frame`. The server parses the entry HTML (AngleSharp) and inlines the `<script src>` and `<link rel="stylesheet">` files of the block's own folder. It removes other external scripts and style sheets, `<base>` and every `<meta http-equiv>`. It puts the SDK and a `<meta http-equiv="Content-Security-Policy">` with the §5.6 policy first in the head, so the policy also holds as `srcdoc`. The header adds `sandbox allow-scripts`, `nosniff` and `no-referrer`. The SDK source is embedded in the server from `web/src/lib/home/sdk/`. A pack version never changes, so the document is cached as immutable.
  - The browser loads the frame by `src` with the session cookie. The native apps load it from their web host's frame route, `/_frame/<frame path>` (D73), which fetches it with the bearer token and answers under `sandbox allow-scripts`; `frameUrl()` in `web/src/lib/api/client.ts` picks the URL. An earlier attempt with `srcdoc` failed in the Linux app: an `about:srcdoc` frame inherits the SPA's policy, which refuses inline scripts (D38). The scenario `home` of `scripts/native-linux/app-test.mjs` checks the route: the block starts, gets only its scopes, cannot fetch and is refused an undeclared intent.
  - Storage is the table `home_block_storage` (spec 02): one JSON value of at most 64 KB per user and instance, where the instance is `<design ref>/<block id>`. `GET` and `PUT /api/home/block-storage?instance=` are the endpoints, and `null` removes the value. The host refuses `storage.*` from a block whose manifest does not set `storage: true`.
  - The host answers only messages from its own frame's `contentWindow` that carry `otomo: 1`. It refuses intents the manifest does not declare (`intent_not_declared`) and allows one `notify` per 10 s (`rate_limited`). It runs intents through the page's intent host: `navigate` and `compose` go to the route (`compose` puts the text into the new thread's composer), `openUrl` opens the "Open link?" dialog, `copy` shows a toast whose "Copy" button copies, and `notify` shows a toast prefixed with the block's title.
  - At most 8 frames are loaded at once (`scriptBudget`). A frame loads when it scrolls into view and is unloaded after 30 s out of view or while the tab is hidden. A frame that is not `ready` in 10 s fails. So does one the long-task observer blames for more than 2 s; that observer attributes by the frame's `name`, and browsers that run sandboxed frames in another process report nothing, because there the frame cannot block the page. A failed frame shows "Reload block".
  - `data` messages are sent at most 4 times a second, and only for scopes whose value changed. `resize` heights are pixels, clamped to 0–4000.
  - The host sends `init` only once every declared scope has loaded (or failed), so a block's first data is never empty while the page is still loading.
- **Editors (HD-09).** `web/src/lib/components/home-editor/` (the editor at `/home/edit?design=<name>` or `?theme=<name>`, optional `&tab=` and `&file=`), `components/settings/home-settings.svelte`, and in `web/src/lib/home/`: `pack-draft.svelte.ts` (the draft), `grid-edit.ts`, `contrast.ts`, `schema-form.ts`, `codemirror.ts`, `home-host.svelte.ts` (the providers the home page and the preview share) and `kiosk.svelte.ts`.
  - One draft per editor: the files read so far and the unsaved changes of all tabs; "Save" writes them with `PUT …/files` and `If-Match` as one version. Validation runs 600 ms after a change; the preview runs 300 ms after one through `POST /api/home/packs/{id}/preview?design=`, so the server sanitizes and scopes the draft's CSS as it does for saved designs. A theme alone is previewed in Room's layout through a design `otomo-theme-preview` that only the preview request carries. The preview's blocks get live data, or the catalog's `sampleData` (`GET /api/home/catalog`) with "Sample data".
  - Grid editor: moves and resizes snap to cells; blocks the moved one would overlap are pushed down; a resized `auto` block gets a fixed height. Arrow keys move the focused block, Shift+arrows resize it, Enter opens its settings and Delete removes it. Undo and redo cover the layout. The block picker lists built-in blocks (title, description, data scopes) and the local pack's script blocks; the settings dialog builds fields from the option schema (`$ref`s into its `$defs` followed; options without a matching control are edited as JSON).
  - Theme editor: contrast is computed in the browser with the server's pairs and defaults (`contrast.ts`, colors read through a canvas, `var()` resolved). "Allow for the whole app" sets the theme's `appWide`; it is disabled while a pair is below 4.5:1. Choosing the app theme is HD-12. Uploads go to `assets/` under a lowercase name.
  - Code editor: CodeMirror 6 (`codemirror` and its `lang-liquid`, `lang-css`, `lang-json`, `lang-javascript` packages), imported on demand. The validation panel opens an issue's file at its line.
  - Settings → Home has Designs (Use on all devices or on phones, Preview, Customize or Edit, Delete for local designs, which removes the design file and its `.liquid`, `.css` and preview), Themes (Edit for local themes, New theme) and Packs (versions and history; restore for the local pack; export, check for updates and uninstall; import, HD-10). "Customize" on the home page edits a local design or copies another one first.
  - Kiosk mode hides the rail, the bars and the side panel, and shows the connection and the count of pending input requests in a corner overlay. Full screen uses the Fullscreen API ("Open as display" asks for it from the click); WebKitGTK puts the Linux app's window in full screen for it. `NativeBridge.setFullscreen` for the macOS and Windows apps is not built yet.
  - The e2e test restores the version made by the copy (the one before its save) rather than version 1, because earlier tests of the suite write to the same local pack.
- **Sharing (HD-10).** `Home/HomePackZip.cs` (reading and writing pack zips), `Home/HomePackSharing.cs` (export, import preview, update checks, workspace packages) and `Home/HomePackDownloader.cs` (URL and GitHub downloads); in the SPA `components/settings/home-pack-import.svelte`, `pack-import-preview.svelte`, `home-pack-export.svelte` and `home/pack-sharing.ts`.
- **Agent tools (HD-11).** `Home/HomeControl.cs` (the eight tools, listed in `WorkspaceControl.Tools`) and `Home/HomePackAgents.cs` (the local pack's files and the paths the active designs show). D71's exemption is `IApprovalExemption` on `WorkspaceAgentTool` (spec 15 §6.1 rule 2): a write is exempt unless a changed path is a file of a design on the user's home page (home or phone): the design, its template and CSS, its theme and theme CSS, its script blocks and the assets these use. Writes always go to `local/local` (no `pack` argument; `pack.json` is the server's). Validation errors are a tool error listing `path:line:col code: message` and saving nothing. `upload_home_asset` takes a file of the file service (a chat upload, tool output or artifact file, at most 5 MB). `install_home_pack` installs the zip the user saw: without `sha256` it pins the SHA-256 of the approved card's import preview, so a file that changed at the URL after the card was shown fails with `checksum_mismatch`. The skill is `sandbox/skills/home-design/SKILL.md` (no scripts), given to every agent with workspace control. In the SPA `components/inputs/home-design-preview.svelte` and `approval-home-surface.svelte` (an inert home surface with its own home host, laid out at 1100 px and scaled) and `home/approval-preview.ts`.
- **App-wide themes (HD-12).** `Home/HomeAppThemes.cs`: `GET /api/home/app-themes` lists the built-in pack's and every stored pack's themes with `appWide: true` whose contrast checks pass now (a pack saved under older rules is checked again). Status and risk tokens below 3:1 against the theme's background in a scheme (WCAG's minimum for non-text, `HomeContrast.WeakStatusTokens`), or that cannot be read, are left out of that scheme's tokens, so they keep the defaults. Saving `appearance.appTheme` checks the choice against that list (`400 invalid_app_theme`) when it changes; a theme that stops qualifying later is simply not applied (Settings says so). Deleting a pack resets `appTheme` like the `home` preference. In the SPA `home/app-theme.svelte.ts` sets the tokens on the root element (`surfaceTheme`'s properties; fonts through `data-app-font-*` and `@font-face` with asset URLs), never the background or CSS. A theme with one scheme sets the app's mode while it applies (`preferences.forcedMode`), because its tokens were checked against that scheme's defaults; Settings → Appearance then disables the mode buttons and the accent with a note. Safe mode and a choice that is not listed show the default theme. The last applied tokens are kept in `localStorage` (`otomo.appTheme`) for the first paint. The status bar: after each change the root's painted background goes to `NativeBridge.setThemeColor({ color, dark })` (spec 19 §5.6): the browser sets `<meta name="theme-color">`; Android colors the status and navigation bars (the window background on Android 15+, edge to edge) and picks light or dark icons (`AndroidThemeColor`, not yet run on a device); iOS, macOS, Windows and Linux keep `NoThemeColor`.
- **Gallery (HD-13).** `Home/HomeGallery.cs` (a singleton): each index of `Otomo:Home:GalleryIndexes` is read through the SSRF guard (at most 2 MB) when first asked for and again an hour later; a failed read keeps the last good entries and reports the error per index. Index content is untrusted: an entry needs a pack key (not `local/local` or `otomo/otomo`), title, SemVer version, `https` URL, a 64-hex `sha256` and an author ID, or it is left out; text is length-limited, links that are not `https` are dropped, at most 1,000 entries per index and 6 previews per entry, the first entry of a key wins. `GET /api/home/gallery` keeps the indexes' order (they are curated), searches title, key, description, author, design and block names and tags, filters by tag, and pages with an opaque offset cursor; each entry carries `supported` (its `homeApi`), `installedVersion` and `updateAvailable`. Previews are only URLs an entry lists, PNG, JPEG, WebP or GIF by their bytes (no SVG), at most 2 MB, kept an hour (64 MB in all). Install looks the entry up on the server, so the hash always comes from the index; a zip with another key is `400 pack_key_changed`. "Check for updates" of a gallery pack reads the index entry, not the zip, whose URL names one version; Update installs from the gallery. In the SPA the Gallery tab (`settings/home-gallery.svelte`) shows when the server has an index, with search, tags, "Load more", and the import preview above the list. For Playwright, `Otomo:Testing:HomeFetchDir` replaces the fetcher with `DirectoryHomePackFetcher` (testing only), which answers `https://<host>/<path>` from `tests/fixtures/home-gallery` (built by its `make.py`).
- **Built-in designs (HD-14).** `Home/BuiltIn/` now holds the six designs of §6.2, the themes Mission, Terminal, Synthwave and Pixel (all dark; Mission, Terminal and Synthwave are `appWide`), the script block `horizon` (a canvas grid floor that stops when hidden and draws one still frame with reduced motion), `assets/synthwave-sky.svg`, a README with the licenses, and `previews/*.webp`. Kanban has no theme, so it follows the app theme in light and dark; its columns come from thread states: `waiting` and `failed` are Needs you, `running` is Working, or Waiting when the agent has delegations open (`delegatingTo`), and `idle` is Done. **Mission control has no `screen` block**: the block needs an agent, which a built-in design cannot name, so its screens are one Customize away; the agents grid, inbox, running now, delegations, usage, next jobs and the composer fill it. The pixel font is not a third-party font: "Otomo Pixel" (5×7 pixels, printable ASCII) is drawn in `scripts/home/make-pixel-font.mjs`, which writes TrueType tables and wraps them in WOFF2 with the null transform and Node's Brotli (no font tooling), deterministically, under OFL-1.1. `HomePackTests.The_built_in_pack_is_valid` validates the pack without home data and against the catalog's sample data with no errors, warnings or removals. Playwright test 46 shows each design as the home page in each scheme its theme allows, runs axe, checks the pack font loaded and the script block's frame exists, and saves the page and the surface; `scripts/home/make-previews.sh` makes the 1600×1000 WebP previews from the surface screenshots. Writing the templates turned up a client sanitizer bug of HD-07: DOMPurify dropped attribute values that start like an unknown URL scheme, so `<otomo-block type="script:…">` lost its type and `format="HH:mm"` its format; the sanitizer now keeps every attribute of `otomo-block` and `otomo-link` after the allow-list's own checks (`otomo-link href` keeps its `https:` rule, and `javascript:`/`data:` values are still dropped). A template is placed in a container of the surface, so `:root` layout rules do not reach its children; the built-in templates wrap their content in one element, and the guide and the skill say so. The guide is `docs/guides/home-designs.md`; `docs/security.md` covers template output, assets, downloads, agents and app-wide themes.
  - **Realm** came after HD-14, on request, as a seventh built-in design: the block `realm-map` draws everything on a canvas without assets (plain JavaScript in `blocks/realm-map/world.js`, about 90 KB of the 256 KB a text file may have), declares the scopes `agents`, `inbox`, `delegations`, `jobs`, `knowledge` and `usage` and only the intent `navigate`, runs at about 30 frames a second while visible, and draws a still picture with reduced motion. Its option `sky` (`auto`, `day`, `dusk`, `night`) fixes the time of day. The template shows the screens of up to three agents with a computer, so Realm covers the screens Mission control cannot. Test 46 runs it with axe and checks that the block becomes ready.
  - Not done in HD-01 to HD-14 although §7 describes them: the axe check in the editor's validation panel, and the command palette entries "Change home design…", "Safe mode" and "Open home as display".
  - Zips: entries with `\`, a leading `/`, empty, `.` or `..` segments, or Unix link bits are refused (`400 invalid_pack_zip`), and so is an entry over 64 KB that unpacks to more than 100 times its compressed size; at most 2,000 files and the pack size unpacked. A zip whose `pack.json` is in one top folder (a GitHub archive) is read from that folder. Exports are sorted with a fixed date, so the same files give the same zip.
  - Export of the local pack: every text file has `local/local#` replaced by the new key; references to installed packs become `dependencies` (`^<installed version>`); the manifest is made from the files as for the local pack, with the request's name, title, author, version, license and description; the result is validated before it is sent. Without `items` it exports everything. Installed and built-in packs export their current files as they are.
  - Import: the preview lists items with previews (PNG, JPEG or WebP up to 512 KB as data URLs), script blocks with their `data`, `intents` and `storage`, dependencies with the installed version, `replaces`, `downgrade`, the validation result, the zip's SHA-256, size and file count. The SPA installs a URL import with the previewed zip's SHA-256, so it installs what was shown. The source is `{ kind: "file", sha256 }` for uploads and `{ kind: "url", url, sha256 }` for URL imports (the URL as given, e.g. the GitHub repository).
  - URL downloads go through `PublicHttpFetcher` (`IHomePackFetcher`, replaced by a fake in tests) with a 30 s timeout and the pack size limit; the URL and the final URL after redirects must be `https`; `Otomo:Home:AllowUrlImport=false` turns URL import off (`403 url_import_disabled`). GitHub: `GET api.github.com/repos/<owner>/<repo>/releases/latest` for an asset ending in `.otomo-pack.zip`, else the repository's `default_branch` and `codeload.github.com/<owner>/<repo>/zip/refs/heads/<branch>`.
  - Updates: "Check for updates" downloads the source and compares the manifest version (SemVer); the version found is kept in memory per pack while the server runs and makes `updateAvailable` true until a newer version is installed. A source that now holds another key is `400 pack_key_changed`.
  - Workspace package: `home/<author>/<name>.zip` per pack (the local pack as `home/local/local.zip`, left out while empty) and `home/sources.json` (key → source). Import order: … slash commands, home packs (installed first, then the local pack), preferences. An installed pack that exists is skipped unless `overwrite`; the local pack gets the files whose paths are free (with `overwrite` the package's files replace it), and files that differ are reported.
- **`home` preference.** Key `home` in `Preferences/Schemas/home.schema.json`, default `{ designId: null, phoneDesignId: null, kiosk: { hideRail: false } }`, merged over the defaults like `appearance`. `appearance` gains `appTheme` in HD-12 (its `theme` already holds light, dark or system).

## 10. Tests

- Validator fixtures per rule (HD-03) and Liquid conformance fixtures shared by Fluid and liquidjs (HD-07).
- A sanitizer corpus of known XSS vectors (OWASP cheat sheet, mutation XSS cases for DOMPurify) run through both sanitizers.
- E2E: each built-in design renders with fake-provider data; a fixture pack with a script block exercises every protocol message.
- Security tests: CSS that tries `url(https://…)`, attribute-selector exfiltration with external URLs, `@import`, overlays over the rail; templates with every forbidden element; script blocks trying `fetch`, `WebSocket`, `window.open`, `top.location`, form submission.

## 11. Open questions / later

- **A community gallery** repository with review rules and CI that validates packs with `otomo-server validate-pack` (a CLI around `HomePackValidator`).
- **Screenshots for agents**: a `snapshot_home` tool that renders a design to an image (headless Chromium in a sandbox with the `full` image, or the server) so agents can see what they made.
- **Template partials** (`render` with pack snippets) and shared block libraries in `homeApi` 2.
- **Sounds and ambient audio** in themes, opt-in per device.
- **Avatar skins**: themes that dress avatomo faces (frames, palettes, pixelation) without replacing the face (D65).
- **More pages**: designs for agent profiles or a per-agent home.
- **Per-user designs in multi-user workspaces**: today packs belong to the workspace and the `home` preference picks one per user.
- **Acting intents** (send a prompt, start a job, run a slash command) with a one-time approval in a host dialog, possibly remembered per design and intent, once there is demand and a clear consent design. Needs a new decision next to D70.
