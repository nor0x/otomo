# Home designs: themes, templates, blocks and packs

This guide is for people who want to change what otomo's home page (`/`) looks like, by hand or with an agent, and for
authors who share their designs. The behavior is specified in [spec 26](../specs/26-home-designs.md); the security
model is in [`docs/security.md`](../security.md#home-designs-spec-26-d70).

## The parts

- A **theme** sets colors, fonts, corner radius, shadow and an optional background image. It never moves anything.
- A **design** says what the home page shows and where: blocks on a 12-column **grid**, or a **template** of HTML and
  Liquid with its own CSS. A design may name a theme; without one it follows your app theme.
- A **script block** is a small HTML page of your own that runs in a sandboxed frame inside a design: a canvas
  animation, a custom chart.
- A **pack** holds themes, designs, script blocks and assets, with a `pack.json` manifest. Packs are how designs travel.

Three kinds of packs show in **Settings → Home → Packs**:

| Pack | What it is |
|---|---|
| `otomo/otomo` | The built-in designs and themes. Read-only; it changes with otomo. |
| `local/local` | Your own pack. Everything you or your agents make goes here, with a version history. |
| Installed | Packs imported from a file, a URL or a gallery. Read-only; updated by installing a newer version. |

Items refer to each other as `<pack>#<name>`: `otomo/otomo#room`, `local/local#night-ops`. Inside a pack the bare
name is enough.

## Choosing and changing a design

**Settings → Home → Designs** lists every design. **Use** makes it your home page (or only on phones), **Preview**
opens it without choosing it, and **Customize** copies it into your local pack and opens the editor:

- the **grid editor** for grid designs (drag, resize, block options),
- the **theme editor** for colors, fonts and the background, with the contrast checks,
- the **code editor** for templates, CSS, themes and script blocks, with live preview, validation and history.

If a design breaks your home page, open `/?safe` or press **Ctrl+Shift+H** (**Cmd+Shift+H** on macOS): safe mode shows
the default Room design until you leave it. `/?kiosk` (or **Open as display**) shows the home page full screen for a
wall display.

### The built-in designs

They are written in the same format and are the best examples to copy from (**Customize**, or read them in
`src/Otomo.Server/Home/BuiltIn/`).

| Design | Kind | What to learn from it |
|---|---|---|
| Room | grid | The default: the room and your board of widgets. |
| Mission control | grid | A dense dashboard of built-in blocks with the dark, compact Mission theme. |
| Kanban | template | `where` and `concat` to sort threads into columns; follows your app theme in light and dark. |
| Terminal | template | `case` for status tags, a table, theme CSS (a scanline) and a reduced-motion-aware animation. |
| Synthwave | template | A theme with background art (SVG) and the script block `horizon` drawn on a canvas. |
| Pixel party | template | A pack font (`asset:` WOFF2) as the theme's fonts, and CSS driven by data through `--fill`. |
| Realm | template | A large script block (`realm-map`) with several data scopes, hover details and `navigate` intents, and a template that loops over agents to place `screen` blocks. |
| Doodle | template | Inline SVG drawings with HTML over them, `agent-avatar` blocks as heads, a per-agent color worked out in Liquid, and a seamless background drift that stops under reduced motion. |

## Asking an agent

An agent with **Workspace control** (Agent editor → Delegation & workspace control → "Let this agent manage the
workspace") can design your home page with its home tools (`get_home`, `read_home_files`,
`validate_home_files`, `write_home_files`, `edit_home_file`, `upload_home_asset`, `set_home_design`,
`install_home_pack`) and the built-in skill `home-design`. Ask for what you want ("a wall display for the research
crew, dark, with their screens"). It writes into your local pack and validates before saving. Attaching the
`home-design` skill alone gives an agent no tools. Claude Code and Codex agents get the same tools from otomo's MCP
server, during runs that otomo starts.

Approvals (D71): drafts are free. Writing files of the design on your home page (or its theme, template, CSS, script
blocks and their assets) asks you first, with the page before and after side by side. Switching your home page and
installing a pack always ask. Agents cannot delete packs, change your app theme or turn on kiosk mode.

## Pack layout

```
pack.json                       the manifest
README.md                       optional
themes/<name>.json              themes, with optional themes/<name>.css
designs/<name>.json             designs; templates add designs/<name>.liquid and designs/<name>.css
blocks/<name>/block.json        script blocks: the manifest and blocks/<name>/index.html (+ its scripts and styles)
assets/**                       images (png, jpeg, webp, gif, avif, svg) and fonts (woff2), 5 MB each
previews/<name>.webp|png        preview images, 1600×1000
```

```json
{
  "schema": "otomo.pack/v1",
  "name": "night-ops",
  "title": "Night ops",
  "version": "1.0.0",
  "description": "A dark wall display for the research crew.",
  "author": { "id": "sam", "name": "Sam" },
  "license": "MIT",
  "homeApi": 1,
  "themes": [{ "name": "night-ops", "title": "Night ops", "file": "themes/night-ops.json" }],
  "designs": [{ "name": "wall", "title": "Wall", "file": "designs/wall.json", "preview": "previews/wall.webp" }],
  "blocks": [{ "name": "radar", "title": "Agent radar", "file": "blocks/radar/block.json" }]
}
```

The key of this pack is `sam/night-ops`. In the local pack, the server keeps `pack.json`; you only write the other
files. A pack is at most 25 MB unpacked and 2,000 files.

## Themes

```json
{
  "title": "Mission",
  "scheme": "dark",
  "tokens": {
    "background": "#0b1220", "foreground": "#e6edf7",
    "surface": "#111a2e", "surface-foreground": "#e6edf7",
    "muted": "#16203a", "muted-foreground": "#a3b3cc",
    "border": "#26355a", "primary": "#5cc8ff", "primary-foreground": "#06121f",
    "status-running": "#5cc8ff", "status-waiting": "#ffcc4d",
    "radius": "6px", "font-body": "inter", "font-heading": "inter", "font-mono": "jetbrains-mono"
  },
  "background": { "image": "asset:assets/stars.svg", "size": "cover", "position": "bottom", "overlay": "#0b122066" },
  "css": "themes/mission.css",
  "appWide": true
}
```

- `scheme` is `light`, `dark` or `both`; with `both`, `tokens` has `light` and `dark` objects.
- Tokens are the app's theme variables without `--`: `background`, `foreground`, `surface`, `surface-foreground`,
  `muted`, `muted-foreground`, `border`, `input`, `ring`, `primary`, `primary-foreground`, `accent`,
  `accent-foreground`, `destructive`, `destructive-foreground`, `status-ok|running|waiting|error|idle|offline`,
  `risk-low|medium|high`, `chart-1` to `chart-8`, `chart-grid`, `chart-other`, `radius`, `shadow` and the fonts
  `font-body`, `font-heading`, `font-mono`. `GET /api/home/catalog` lists them. A token you leave out keeps the
  default theme's value.
- Fonts are a built-in name (`system-sans`, `system-serif`, `system-mono`, `inter`, `jetbrains-mono`) or a WOFF2 file
  of the pack: `"asset:assets/fonts/my-font.woff2"`. CSS cannot load fonts (`@font-face` is removed).
- **Contrast**: foreground on background, surface-foreground on surface, primary-foreground on primary and
  muted-foreground on background need 4.5:1. Below that is a warning, and an error for `appWide` themes.
- `appWide: true` offers the theme in **Settings → Appearance → Theme**, which recolors the whole app with its tokens
  (never its CSS or background). Status colors below 3:1 against the background keep the defaults there.

## Grid designs

```json
{
  "title": "Wall",
  "theme": "night-ops",
  "layout": {
    "kind": "grid",
    "columns": 12, "rowHeight": 56, "gap": 12, "phone": "stack",
    "blocks": [
      { "id": "hello", "type": "greeting", "x": 0, "y": 0, "w": 8, "h": 1, "frame": "none" },
      { "id": "clock", "type": "clock", "x": 8, "y": 0, "w": 4, "h": 1, "frame": "none", "options": { "format": "HH:mm" } },
      { "id": "crew", "type": "agents", "title": "Crew", "x": 0, "y": 1, "w": 8, "h": 6,
        "options": { "view": "grid", "show": ["activity", "stats"] } },
      { "id": "needs", "type": "inbox", "title": "Needs you", "x": 8, "y": 1, "w": 4, "h": 3 },
      { "id": "screen", "type": "screen", "x": 8, "y": 4, "w": 4, "h": 3, "options": { "agent": "@browser", "mode": "snapshot" } },
      { "id": "radar", "type": "script:radar", "x": 0, "y": 7, "w": 4, "h": 4, "frame": "bare" }
    ]
  }
}
```

- `x` 0–11, `w` 1–12, `h` 1–24 rows or `"auto"`; blocks may not overlap; `rowHeight` 24–240, `gap` 0–48; at most 60
  blocks.
- `frame` is `card` (default), `bare` (title, no card) or `none`; `class` adds CSS classes of the theme.
- `phone` is `stack` (blocks one under another) or `fallback` (Room on phones).
- The block types and their options are in [spec 26 §5.4](../specs/26-home-designs.md#54-built-in-blocks) and
  `GET /api/home/catalog`: `room`, `board`, `agents`, `agent`, `agent-avatar`, `greeting`, `composer`,
  `quick-prompt`, `prompts`, `thread`, `threads`, `screen`, `delegations`, `knowledge-base`, the widgets (`inbox`,
  `running-now`, `upcoming-jobs`, `job-status`, `usage`, `pinned-artifacts`, `artifact`, `markdown`), `clock`,
  `image` and `link`. Blocks about one agent, thread or base name it (`"agent": "@slug"`); one that no longer exists
  shows "not found" instead of breaking the page.

## Template designs

```json
{ "title": "Party", "theme": "pixel", "layout": { "kind": "template", "template": "designs/party.liquid", "css": "designs/party.css" } }
```

```liquid
<main class="party">
  <h1>{{ user.greeting }}, {{ user.name }}</h1>
  <ol class="slots">
    {% for agent in agents limit: 6 %}
    <li class="slot status-{{ agent.status | downcase }}">
      <otomo-block type="agent-avatar" agent="{{ agent.id }}" size="72" frame="none"></otomo-block>
      <strong>{{ agent.name }}</strong>
      <div class="bar" style="--fill: {{ agent.stats.runsToday | times: 10 | at_most: 100 }}%"></div>
      <p>{{ agent.activity | default: "Resting" }}</p>
      <otomo-link to="agent" agent="{{ agent.id }}">Talk</otomo-link>
    </li>
    {% endfor %}
  </ol>
  {% if inbox.count > 0 %}<otomo-link to="inbox" class="alert">{{ inbox.count }} waiting</otomo-link>{% endif %}
  <otomo-block type="composer" placeholder="What should the party do?" frame="none"></otomo-block>
</main>
```

- **Liquid** (the Shopify dialect) with the tags `if`, `unless`, `case`, `for`, `assign`, `capture`, `comment` and
  `raw`, the standard filters, and otomo's `relative_time`, `duration`, `status_label`, `number_short`, `money` and
  `agent` (an ID or `@slug` → the agent). Output is HTML-escaped.
- **Liquid only in text and attribute values**, never in a tag name, an attribute name or a `<style>` element.
- **The data** (`HomeDataDto`, spec 26 §5.3): `user` (`name`, `greeting`, `partOfDay`), `workspace`, `now`, `agents[]`
  (`id`, `slug`, `name`, `status`, `group`, `activity`, `pending`, `delegatingTo[]`, `hasComputer`, `stats`),
  `inbox` (`count`, `items[]`), `threads.recent[]` (`state`: `running`, `waiting`, `idle`, `failed`), `delegations[]`,
  `jobs`, `artifacts`, `knowledge`, `prompts`, `usage`. The page loads only the scopes your template uses and
  re-renders when they change; blocks inside keep their state.
- **HTML** is an allow-list: structure and text elements, lists, tables, `details`, `progress`, `meter`, `img` with
  `asset:` sources, a safe SVG subset, `a` with `https:` links only. Scripts, frames, forms, `style` elements and event
  attributes are removed, and validation tells you what and where.
- `<otomo-block type="…">` places a block; its other attributes are its options. `<otomo-link to="…">` goes to a page
  of the app (`agent`, `agent.chat`, `thread` with `agent` and `thread`, `inbox`, `library`, `jobs`, `knowledge`,
  `settings`…). Links that leave otomo show the full address first.
- **CSS** is scoped to the home surface: `:root` means the surface, every selector stays inside it, `url()` only
  reaches `asset:` files, and `@import` and `@font-face` are removed. `position: fixed` stays inside the surface.
  The template is placed in a container of the surface, so put it in one element of your own (`<main class="party">`)
  and lay that out: rules on `:root` do not reach the template's children.
- `style="--fill: {{ … }}%"` is how data drives CSS.

## Script blocks

`blocks/horizon/block.json`:

```json
{
  "title": "Neon horizon",
  "entry": "index.html",
  "data": [],
  "intents": [],
  "options": { "type": "object", "properties": { "speed": { "type": "number", "minimum": 0, "maximum": 4 } } },
  "minSize": { "w": 4, "h": 2 },
  "background": "transparent"
}
```

- `data` lists the home data scopes the block may read (`agents`, `delegations`…), shown to users before they
  install the pack. `intents` lists what it may ask the host for: `navigate`, `compose` (fills the composer, never
  sends), `openUrl` (asks first), `copy`, `notify`. `storage: true` keeps 64 KB of JSON per block and user.
- The block runs in `<iframe sandbox="allow-scripts">` without network: no `fetch`, no external scripts, styles,
  images or fonts. Everything comes through the SDK, which the server inlines into the frame:

| SDK | |
|---|---|
| `otomo.ready()` | Call once your handlers are set; the host answers with `init`. |
| `otomo.on('init' \| 'data' \| 'theme' \| 'visibility', fn)` | `init` carries `options`, `data`, `tokens`, `scheme`, `locale`, `reducedMotion`, `size`. |
| `otomo.data`, `otomo.options`, `otomo.tokens` | The current values. Tokens are also CSS variables `--otomo-<token>`. |
| `otomo.asset('assets/x.png')` | A `blob:` URL of a file of the pack. |
| `otomo.storage.get()`, `otomo.storage.set(value)` | Per-instance storage, if declared. |
| `otomo.intent('navigate', { to: 'agent', agent: id })` | Asks the host; resolves when it was done. |
| `otomo.resize(height)` | The height in pixels, for blocks of natural height. |

- Stop animating when `visibility` says the block is hidden, and draw a still picture when `reducedMotion` is true.
  A block that is not ready within 10 seconds, or blocks the page for more than 2 seconds, is unloaded. At most 8
  frames load at once.
- To try a block outside otomo, open its `index.html` with the SDK
  ([`web/src/lib/home/sdk/otomo-block.js`](../../web/src/lib/home/sdk/otomo-block.js), MIT) in a frame and play the
  host:

```html
<iframe id="block" sandbox="allow-scripts" src="index.html" style="width: 600px; height: 300px"></iframe>
<script>
  const frame = document.getElementById('block');
  addEventListener('message', (event) => {
    if (event.source !== frame.contentWindow || event.data?.otomo !== 1) return;
    if (event.data.type === 'ready')
      frame.contentWindow.postMessage({
        otomo: 1, type: 'init', instanceId: 'test', options: { speed: 1 }, data: {},
        tokens: { primary: '#ff4fd8', ring: '#3cf2ff' }, scheme: 'dark', locale: 'en', reducedMotion: false,
        size: { w: 12, h: 3 }
      }, '*');
  });
</script>
```

Add `<script src="otomo-block.js"></script>` before your own script in `index.html` while you test this way; in
otomo the server inlines the SDK itself.

## Validation

Every save, import and agent write runs the same checks: the manifest, every file against its schema, references
between items, grid placement and block options, templates (parsed, rendered against your home data, sanitized),
CSS (sanitized), contrast, and the sizes. Errors carry the file, line and column and save nothing. Warnings save,
and the editor's validation panel lists them with what the sanitizer removed.

## Sharing

- **Export** (**Packs → Export**): a zip, `<author>-<name>-<version>.otomo-pack.zip`. Exporting from your local pack
  asks for a name, title, author ID, version and license, lets you pick designs, takes along the themes, blocks and
  assets they use, and rewrites `local/local#x` to the new key.
- **Import** a zip or a URL: an `https` URL of a zip, or `https://github.com/<owner>/<repo>` (the latest release's
  asset ending in `.otomo-pack.zip`, else the default branch with `pack.json` at the root or in one top folder).
  A preview shows the pack, its designs, what its script blocks can see and ask for, and what it replaces; nothing
  installs before **Install**. **Check for updates** reads the source again.
- **A link**: a design reference such as `sam/night-ops#wall` and the pack's URL are enough for someone else or an
  agent to install and use it.
- **Configuration export** (Settings → Storage & backup, the workspace package of spec 20) carries the local pack, the
  installed packs and your `home` preference.

### Galleries

A gallery is a JSON index the server reads; set its URL in `Otomo:Home:GalleryIndexes` (an array; an environment
variable `OTOMO__HOME__GALLERYINDEXES__0=https://…`) and **Settings → Home** gains a Gallery tab. There is no built-in
gallery.

```json
{
  "schema": "otomo.gallery/v1",
  "title": "Community packs",
  "packs": [{
    "key": "sam/night-ops", "title": "Night ops", "version": "1.2.0", "description": "A dark wall display.",
    "author": { "id": "sam", "name": "Sam", "url": "https://example.com" }, "tags": ["dark", "wall"],
    "homeApi": 1, "url": "https://example.com/sam-night-ops-1.2.0.otomo-pack.zip",
    "sha256": "<64 hex characters: the SHA-256 of the zip>",
    "previews": ["https://example.com/night-ops-wall.webp"], "designs": ["Wall"], "blocks": ["Agent radar"],
    "updatedAt": "2026-12-01T00:00:00Z"
  }]
}
```

The server reads each index at most once an hour, loads the preview images itself (so the browser never contacts the
gallery), and installs an entry only if the zip's SHA-256 matches the index. Entries with a missing or invalid field
are left out. `Otomo:Home:AllowUrlImport=false` turns off URL imports and gallery installs.

## The built-in pack's sources

`src/Otomo.Server/Home/BuiltIn/` is embedded in the server. Two scripts make its binary files:

```bash
node scripts/home/make-pixel-font.mjs
```

builds `assets/fonts/otomo-pixel.woff2`, the Otomo Pixel font (OFL-1.1) drawn in that script, and

```bash
npm --prefix web run test:e2e -- e2e/01- e2e/46-home && ./scripts/home/make-previews.sh
```

renders every built-in design in Playwright (with axe in each scheme it allows) and turns the screenshots into
`previews/*.webp`.
