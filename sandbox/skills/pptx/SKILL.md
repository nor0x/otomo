---
name: pptx
description: Create PowerPoint presentations (.pptx) from a JSON outline with python-pptx, optionally on a template master. Use when the user asks for slides, a deck, or a PowerPoint file.
---

# PowerPoint decks (.pptx)

Write the deck as a JSON outline and build it:

```bash
python3 ~/.otomo/skills/pptx/scripts/build_pptx.py deck.json deck.pptx
python3 ~/.otomo/skills/pptx/scripts/build_pptx.py deck.json deck.pptx --template master.pptx
```

## Outline JSON

```json
{
  "title": "Q3 review",
  "subtitle": "Sales team, October 2026",
  "slides": [
    { "layout": "section", "title": "Results" },
    { "title": "Highlights", "bullets": ["Revenue up 12%", ["Europe +18%", "Asia +9%"], "Two new partners"], "notes": "Mention the partner names." },
    { "layout": "two-column", "title": "Before and after", "left": ["Manual reports", "Weekly"], "right": ["Automated", "Daily"] },
    { "layout": "image", "title": "Revenue trend", "image": "revenue.png" },
    { "layout": "table", "title": "By region", "table": { "header": ["Region", "Revenue"], "rows": [["Europe", "1.2M"], ["Asia", "0.6M"]] } },
    { "layout": "closing", "title": "Thank you", "subtitle": "Questions?" }
  ]
}
```

- `layout` is `bullets` (default), `section`, `two-column`, `image`, `table`, `closing` or `title`. A nested list in `bullets` indents those items one level.
- `notes` become speaker notes. Image paths are relative to the JSON file; make charts with matplotlib first (`dpi=200`).
- Without `--template` the deck is 16:9 with the default theme. With a template, its slide master and layouts are used (layouts are picked by their usual names: Title Slide, Title and Content, Section Header, Two Content, Title Only). An output type template, if there is one, is in `~/.otomo/templates/`.

Keep slides short: at most about six bullets of a few words each; put details in the notes.

## Checking the result

`python3 ~/.otomo/skills/pptx/scripts/build_pptx.py --outline deck.pptx` prints the titles and text of every slide of an existing deck (also useful to read decks the user uploads).

Publish the file (e.g. `publish_artifact` with kind `pptx`) or tell the user its path.
