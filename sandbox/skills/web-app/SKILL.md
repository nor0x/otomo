---
name: web-app
description: Scaffold, build and check a small static web app (HTML, CSS, JavaScript, no build step) and preview it from the sandbox. Use when the user asks for a web page, a small interactive tool, a dashboard or a prototype to open in the browser.
---

# Static web apps

Start from the scaffold, then edit the files:

```bash
python3 ~/.otomo/skills/web-app/scripts/scaffold.py my-app --title "Budget planner"
```

This creates `my-app/index.html`, `styles.css`, `app.js` and `README.md`: a responsive page with light and dark mode, a header, a main area and an example of state, events and rendering in plain JavaScript (ES modules, no framework, no build step). Use `--template dashboard` for a page with a card grid and a data table.

## Rules

- Keep everything in the app folder and reference files with relative paths (`./app.js`). No `file://` paths.
- Prefer no external dependencies. If you need a library, load a pinned version from a CDN (`https://cdn.jsdelivr.net/npm/<name>@<version>`) and say so; the page then needs network access.
- Store data in `localStorage` or in a `data.json` next to `index.html` (load it with `fetch("./data.json")`).
- Accessible by default: semantic elements, labels on inputs, visible focus, enough contrast.

## Preview and check

```bash
cd my-app && python3 -m http.server 8000      # run in the background; the port shows up in the sandbox panel
python3 ~/.otomo/skills/web-app/scripts/check_app.py my-app
```

The checker verifies that `index.html` exists and parses, that every local `src`/`href` points to an existing file, and lists external URLs. Fix what it reports.

Publish the folder (e.g. `publish_artifact` with kind `html` for a single page, or `code` for the folder) or tell the user where it is.
