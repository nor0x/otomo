---
name: home-design
description: "Design the user's otomo home page with the home tools (get_home, read_home_files, write_home_files, validate_home_files, set_home_design): grid or template layouts, themes, built-in blocks, Liquid templates and script blocks. Use when the user asks to change, restyle or build their home page, a dashboard of agents, or a theme."
---

# Home designs

The home page (`/`) shows a **design** from a **pack**. You write designs, themes and script blocks into the user's own pack, `local/local`, through the home tools. The built-in pack `otomo/otomo` and installed packs are read-only.

## Workflow

1. `get_home`: what the user has active, the packs with their designs and themes, the block catalog, scopes, intents and limits.
2. Read before you change: `read_home_files` with `design` returns a design and everything it uses. To change a design of another pack, read it there and write a copy into `local/local` under a new name (fix its theme and `script:` references to point to your copies or to the full reference `<author>/<pack>#<name>`).
3. Write a **draft** under a new name with `write_home_files` (or `edit_home_file` for small changes). Drafts need no approval. A write that changes a file of the design the user has on their home page asks the user, so prefer a new design until they want it.
4. Fix what validation reports: write calls return errors with paths, lines and columns and save nothing; `validate_home_files` checks without saving.
5. Ask the user to look: the write result gives the preview link `/?preview=local%2Flocal%23<name>`.
6. Only when the user agrees: `set_home_design` with `local/local#<name>` (`device: "phone"` for phones only). The user approves it.

On Claude Code or Codex the home tools are tools of the `otomo` MCP server (in Claude Code `mcp__otomo__get_home` and so on), and they work only during a run started by otomo.

Every write is a version of the pack; the user can restore any earlier one in Settings → Home → Packs → History.

## Files of a pack

```
designs/<name>.json          a design (required for each design)
designs/<name>.liquid        a template design's markup
designs/<name>.css           a template design's CSS
themes/<name>.json           a theme
themes/<name>.css            optional surface CSS of a theme
blocks/<name>/block.json     a script block manifest
blocks/<name>/index.html     its document (+ .js / .css files in the same folder)
assets/…                     images (png, jpg, webp, gif, svg) and woff2 fonts, at most 5 MB each
previews/<design>.png        a preview image (png, jpg or webp), shown in Settings
```

Names are 1–40 characters: lowercase letters, digits and `-`. The local pack's `pack.json` is kept by the server; never write it. References are `<author>/<pack>#<name>` or a bare name for the same pack: `local/local#my-wall`, `otomo/otomo#room`, `otomo/otomo#default`.

## Layout kind

- **grid**: built-in blocks (and script blocks) placed on a 12-column grid. Choose it for dashboards of agents, threads, screens and widgets. The user can rearrange it in the visual editor later.
- **template**: Liquid + HTML + CSS. Choose it when the look matters more than the arrangement: a game HUD, a mission control, a poster. Built-in blocks are placed with `<otomo-block>`.

### Grid design

```json
{
  "title": "Mission control",
  "description": "Agents on top, live screens, the inbox on the side.",
  "theme": "night-ops",
  "layout": {
    "kind": "grid",
    "rowHeight": 72,
    "gap": 24,
    "phone": "stack",
    "blocks": [
      { "id": "hello", "type": "greeting", "x": 0, "y": 0, "w": 8, "h": 1, "frame": "none" },
      { "id": "clock", "type": "clock", "x": 8, "y": 0, "w": 4, "h": 1, "options": { "format": "HH:mm" } },
      { "id": "agents", "type": "agents", "x": 0, "y": 1, "w": 8, "h": 4, "options": { "view": "grid" } },
      { "id": "inbox", "type": "inbox", "x": 8, "y": 1, "w": 4, "h": 4 },
      { "id": "screen", "type": "screen", "x": 0, "y": 5, "w": 6, "h": 4, "options": { "agent": "@browser", "mode": "snapshot" } },
      { "id": "radar", "type": "script:radar", "x": 6, "y": 5, "w": 6, "h": 4 }
    ]
  }
}
```

`x` 0–11, `w` 1–12, `h` 1–24 rows or `"auto"`, `y` from 0. Blocks must not overlap; `id`s are unique. Optional per block: `title`, `frame` (`card` default, `bare`, `none`), `class` (classes of the theme or design CSS), `options` (checked against the block's option schema). `phone`: `stack` (one column) or `fallback` (the user's phone design).

### Template design

`designs/party.json`:

```json
{ "title": "Party", "theme": "otomo/otomo#default", "options": { "title": "Raid night" },
  "layout": { "kind": "template", "template": "designs/party.liquid", "css": "designs/party.css" } }
```

`designs/party.liquid`:

```liquid
<header class="hud">
  <h1>{{ options.title }}: {{ user.greeting }}, {{ user.name }}</h1>
  <otomo-block type="clock" format="HH:mm" frame="none"></otomo-block>
</header>
<ol class="party">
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
<otomo-block type="composer" placeholder="What should the party do?"></otomo-block>
```

Template rules:

- Liquid only in **text and attribute values**: never in a tag name, an attribute name or a `<style>` element (validation errors).
- Tags: `if`, `unless`, `case`, `for` (`limit`, `offset`, `reversed`), `assign`, `capture`, `comment`, `raw`. No `include` or `render`.
- Filters: the standard Liquid filters plus `relative_time`, `duration`, `status_label`, `number_short`, `money`, `agent` (an ID or `@slug` → the agent object).
- HTML: structural and text elements, tables, lists, `img` (`asset:` sources only), a safe SVG subset, `a` with `https:` only. No `script`, `iframe`, `form`, `input`, `style` elements or event attributes: they are removed with a warning.
- `style` attributes are allowed; drive CSS from data with custom properties (`style="--fill: {{ … }}%"`).
- `<otomo-block type="…">` places a built-in block; its attributes are its options (`agent="@ada"`, `size="96"`). `<otomo-link to="…">` goes to a page of the app.
- Wrap the template in one element of your own (`<main class="party">…</main>`) and lay it out with your CSS: the template is placed in a container of the surface, so rules on `:root` do not reach its children.
- For complete examples, read the built-in designs: `read_home_files` with `pack: "otomo/otomo"` and `design: "kanban"` (or `terminal`, `synthwave`, `pixel-party`, `mission-control`, `realm`, `doodle`; `realm` has a large script block, `doodle` draws with inline SVG).

## Themes

`themes/night-ops.json`:

```json
{
  "title": "Night ops",
  "scheme": "dark",
  "tokens": {
    "background": "#0b1020", "foreground": "#e6ecff", "surface": "#121a33", "surface-foreground": "#e6ecff",
    "muted": "#1a2342", "muted-foreground": "#9aa7cf", "border": "#24305a", "primary": "#5eead4", "primary-foreground": "#04121a",
    "font-body": "inter", "font-heading": "jetbrains-mono"
  },
  "background": { "image": "asset:assets/stars.webp", "size": "cover", "overlay": "rgb(0 0 0 / 0.4)" },
  "css": "themes/night-ops.css"
}
```

- `scheme`: `light`, `dark` or `both`; with `both`, put the values under `tokens.light` and `tokens.dark` (shared ones at the top level).
- Tokens are the app's theme variables without `--` (`get_home` lists all): colors such as `background`, `foreground`, `surface`, `muted`, `border`, `primary`, `accent`, `destructive`, the `status-*` and `chart-*` colors, `radius`, `shadow`, and fonts `font-body`, `font-heading`, `font-mono` (a built-in font: `system-sans`, `system-serif`, `system-mono`, `inter`, `jetbrains-mono`, or `asset:assets/<font>.woff2`). Left-out tokens take the default theme's values. One value per token: no `url()`, quotes or braces.
- Text and background pairs need a contrast of at least 4.5:1 (validation warns below it).

## CSS (themes and template designs)

The server rebuilds and scopes all CSS to the home surface. Removed: `@import`, `@font-face` (use font tokens), `url()` except `asset:` paths, and at-rules other than `@media`, `@supports`, `@container`, `@layer`, `@starting-style` and `@keyframes`. `:root`, `html` and `body` mean the surface. `position: fixed` and `z-index` stay inside the surface. Use `var(--primary)` and the other tokens instead of fixed colors so the design follows the theme. Respect `@media (prefers-reduced-motion: reduce)`.

## Built-in blocks

Agent references are `@slug` or an ID. `get_home` lists all blocks with their data; the most used:

| Block | Options |
|---|---|
| `room` | the room of agents: `groups`, `composer`, `avatarSize` |
| `agents` | `agents`, `group`, `view` (`grid`/`list`/`row`), `show` (`activity`, `stats`, `description`) |
| `agent`, `agent-avatar` | `agent`, `size` (24–256), `actions` (`chat`, `newThread`, `profile`, `computer`) / `expression` |
| `greeting`, `clock` | `format`; `format`, `timeZone` |
| `composer`, `quick-prompt`, `prompts` | `agent`, `placeholder`; `prompts` |
| `thread`, `threads` | `thread` or `agent` + `latest`; `view` (`list`/`kanban`), `agent`, `limit` |
| `screen` | an agent computer's screen: `agent`, `mode` (`live`/`snapshot`), `interval` (5–300 s) |
| `delegations` | `scope` (`active`/`24h`), `layout` (`graph`/`list`) |
| `knowledge-base` | `base`, `search` |
| `inbox`, `running-now`, `upcoming-jobs`, `job-status`, `usage`, `pinned-artifacts`, `artifact`, `markdown`, `board` | widgets (`jobId`, `range`, `limit`, `artifactId`, `content`) |
| `image`, `link` | `src` (`asset:` path), `fit`, `alt`; `to`, `label`, `icon` |

## Home data (templates and script blocks)

Scopes: `user` (`name`, `greeting`, `partOfDay`, `locale`, `timeZone`), `workspace` (`name`), `now`, `agents` (`id`, `slug`, `name`, `status`, `group` = `needsYou`/`working`/`around`/`resting`, `activity`, `pending`, `delegatingTo`, `hasComputer`, `screen`, `stats.threads`/`runsToday`/`tokensToday`/`costToday`), `inbox` (`count`, `items`), `threads.recent`, `delegations`, `jobs.upcoming`/`recent`, `artifacts.pinned`/`recent`, `knowledge.bases`, `prompts`, `usage.today`/`week`/`byAgent`.

## Script blocks

Use one only when no built-in block or template can do it (a canvas animation, a custom chart). It runs in a sandboxed frame without network; data and assets come through the SDK, which the server inlines.

`blocks/radar/block.json`:

```json
{ "title": "Agent radar", "entry": "index.html", "data": ["agents"], "intents": ["navigate"],
  "options": { "type": "object", "properties": { "sweepSeconds": { "type": "integer", "minimum": 1, "maximum": 30 } } },
  "background": "transparent" }
```

`blocks/radar/index.html`:

```html
<!doctype html>
<html>
<head><style>
  body { margin: 0; font: 13px var(--otomo-font-body, sans-serif); color: var(--otomo-foreground); }
  li { cursor: pointer; padding: 2px 0; }
</style></head>
<body>
  <ul id="list"></ul>
  <script>
    const list = document.getElementById('list');
    function render(agents) {
      list.replaceChildren(...agents.map((a) => {
        const li = document.createElement('li');
        li.textContent = `${a.name}: ${a.status}`;
        li.onclick = () => otomo.intent('navigate', { to: 'agent', agent: a.id });
        return li;
      }));
      otomo.resize(document.body.scrollHeight);
    }
    otomo.on('init', (init) => render(init.data.agents ?? []));
    otomo.on('data', ({ scope, value }) => { if (scope === 'agents') render(value); });
    otomo.ready();
  </script>
</body>
</html>
```

- Declare only the `data` scopes it reads and the `intents` it uses; the user sees both before installing a pack.
- SDK: `otomo.ready()`, `otomo.on('init' | 'data' | 'theme' | 'visibility', fn)`, `otomo.data`, `otomo.asset(path)` → a blob URL of a file under `assets/`, `otomo.storage.get()` / `set(value)` (needs `"storage": true`, 64 KB), `otomo.intent(name, args)`, `otomo.resize(height)`. Theme tokens are CSS variables `--otomo-<token>`.
- Intents: `navigate` (`to` = a page name and its IDs), `compose` (fills in the composer; never sends), `openUrl` (`https:`, the user confirms), `copy`, `notify`. No intent sends messages, approves, starts jobs or changes data.
- Stop animating when `visibility` says hidden; keep work light (at most 8 frames run at once and a frame that blocks for 2 s is stopped).

## Design guidance

- Contrast: text at least 4.5:1 against its background, in every scheme the theme has.
- Motion: subtle, and off under `prefers-reduced-motion`.
- Phones: a grid with `phone: "stack"` reads top to bottom by `y` then `x`; for templates, use `@media (max-width: 640px)` or `"phone": "fallback"`.
- Performance: few live `screen` blocks (at most 4 live at once), images in `webp` and small.
- Originality: no names, characters, logos, art or music of existing games, films or brands; make your own.
- Keep the user's agents and what needs them visible: a design should help them see who is working and what waits for them.
