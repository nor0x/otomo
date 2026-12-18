#!/usr/bin/env python3
"""Create a static web app folder: index.html, styles.css, app.js and README.md (no build step).

Usage: scaffold.py FOLDER [--title TITLE] [--template blank|dashboard] [--force]
"""
import argparse
import html
import os
import sys

STYLES = """:root {
  color-scheme: light dark;
  --bg: #ffffff;
  --fg: #18181b;
  --muted: #71717a;
  --card: #f4f4f5;
  --border: #e4e4e7;
  --accent: #2563eb;
  font-family: system-ui, -apple-system, "Segoe UI", sans-serif;
}

@media (prefers-color-scheme: dark) {
  :root { --bg: #09090b; --fg: #fafafa; --muted: #a1a1aa; --card: #18181b; --border: #27272a; --accent: #60a5fa; }
}

* { box-sizing: border-box; }
body { margin: 0; background: var(--bg); color: var(--fg); line-height: 1.5; }
header { padding: 1rem 1.5rem; border-bottom: 1px solid var(--border); }
header h1 { margin: 0; font-size: 1.25rem; }
main { max-width: 960px; margin: 0 auto; padding: 1.5rem; }
.card { background: var(--card); border: 1px solid var(--border); border-radius: 0.75rem; padding: 1rem; }
.grid { display: grid; gap: 1rem; grid-template-columns: repeat(auto-fit, minmax(200px, 1fr)); }
.muted { color: var(--muted); }
button, input, select { font: inherit; padding: 0.5rem 0.75rem; border-radius: 0.5rem; border: 1px solid var(--border); background: var(--bg); color: var(--fg); }
button { background: var(--accent); color: white; border: none; cursor: pointer; }
:focus-visible { outline: 2px solid var(--accent); outline-offset: 2px; }
table { width: 100%; border-collapse: collapse; }
th, td { text-align: left; padding: 0.5rem; border-bottom: 1px solid var(--border); }
ul.items { list-style: none; padding: 0; }
ul.items li { display: flex; justify-content: space-between; padding: 0.5rem 0; border-bottom: 1px solid var(--border); }
"""

BLANK_BODY = """    <section class="card">
      <form id="add-form">
        <label for="item">New item</label>
        <input id="item" name="item" required autocomplete="off">
        <button type="submit">Add</button>
      </form>
      <ul class="items" id="items" aria-live="polite"></ul>
      <p class="muted" id="empty">Nothing here yet.</p>
    </section>"""

BLANK_JS = """// State lives in one object; render() draws it. Saved in localStorage.
const key = "app-items";
const state = { items: JSON.parse(localStorage.getItem(key) ?? "[]") };

const list = document.querySelector("#items");
const empty = document.querySelector("#empty");

function save() {
  localStorage.setItem(key, JSON.stringify(state.items));
}

function render() {
  list.replaceChildren(
    ...state.items.map((text, index) => {
      const li = document.createElement("li");
      li.textContent = text;
      const remove = document.createElement("button");
      remove.type = "button";
      remove.textContent = "Remove";
      remove.setAttribute("aria-label", `Remove ${text}`);
      remove.addEventListener("click", () => {
        state.items.splice(index, 1);
        save();
        render();
      });
      li.append(remove);
      return li;
    }),
  );
  empty.hidden = state.items.length > 0;
}

document.querySelector("#add-form").addEventListener("submit", (event) => {
  event.preventDefault();
  const input = event.target.elements.item;
  state.items.push(input.value.trim());
  input.value = "";
  save();
  render();
});

render();
"""

DASHBOARD_BODY = """    <section class="grid" id="cards"></section>
    <section class="card" style="margin-top: 1rem">
      <h2>Details</h2>
      <table>
        <thead><tr><th scope="col">Name</th><th scope="col">Value</th></tr></thead>
        <tbody id="rows"></tbody>
      </table>
    </section>"""

DASHBOARD_JS = """// Replace the sample data, or load it: const data = await (await fetch("./data.json")).json();
const data = [
  { name: "Visitors", value: 1280 },
  { name: "Sign-ups", value: 96 },
  { name: "Conversion", value: "7.5%" },
];

const cards = document.querySelector("#cards");
const rows = document.querySelector("#rows");

cards.replaceChildren(
  ...data.map(({ name, value }) => {
    const card = document.createElement("article");
    card.className = "card";
    card.innerHTML = `<p class="muted"></p><p style="font-size: 2rem; margin: 0"></p>`;
    card.children[0].textContent = name;
    card.children[1].textContent = String(value);
    return card;
  }),
);

rows.replaceChildren(
  ...data.map(({ name, value }) => {
    const tr = document.createElement("tr");
    for (const text of [name, value]) {
      const td = document.createElement("td");
      td.textContent = String(text);
      tr.append(td);
    }
    return tr;
  }),
);
"""

INDEX = """<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>{title}</title>
  <link rel="stylesheet" href="./styles.css">
  <script type="module" src="./app.js"></script>
</head>
<body>
  <header><h1>{title}</h1></header>
  <main>
{body}
  </main>
</body>
</html>
"""

README = """# {title}

A static web app: open `index.html` through a web server (ES modules do not load from `file://`).

```bash
python3 -m http.server 8000
```

Files: `index.html` (markup), `styles.css` (styles, light and dark), `app.js` (behavior).
"""


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("folder")
    parser.add_argument("--title", default="My app")
    parser.add_argument("--template", choices=["blank", "dashboard"], default="blank")
    parser.add_argument("--force", action="store_true", help="overwrite existing files")
    args = parser.parse_args()
    title = html.escape(args.title)
    body, script = (DASHBOARD_BODY, DASHBOARD_JS) if args.template == "dashboard" else (BLANK_BODY, BLANK_JS)
    files = {
        "index.html": INDEX.format(title=title, body=body),
        "styles.css": STYLES,
        "app.js": script,
        "README.md": README.format(title=args.title),
    }
    os.makedirs(args.folder, exist_ok=True)
    existing = [name for name in files if os.path.exists(os.path.join(args.folder, name))]
    if existing and not args.force:
        print(f"{', '.join(existing)} already exist in {args.folder}; use --force to overwrite", file=sys.stderr)
        sys.exit(1)
    for name, content in files.items():
        with open(os.path.join(args.folder, name), "w", encoding="utf-8") as handle:
            handle.write(content)
    print(f"Created {args.folder}/ ({', '.join(files)})")


if __name__ == "__main__":
    main()
