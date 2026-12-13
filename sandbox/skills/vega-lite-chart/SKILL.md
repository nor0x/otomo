---
name: vega-lite-chart
description: Write correct Vega-Lite v5 chart specs with inline data, check them, and optionally save them as a standalone HTML page. Use when the user asks for a chart, graph or plot that otomo should render interactively.
---

# Vega-Lite charts

otomo renders Vega-Lite v5 specs itself. To answer with a chart, put the spec in a fenced block:

````markdown
```vega-lite
{ "$schema": "https://vega.github.io/schema/vega-lite/v5.json", ... }
```
````

## Rules

- Always set `"$schema": "https://vega.github.io/schema/vega-lite/v5.json"`.
- Inline the data: `"data": { "values": [ { "month": "2026-01", "revenue": 120 }, ... ] }`. Do not use `data.url`; the viewer does not fetch files.
- Every field used in `encoding` must exist in the data rows. Give each encoding a `type`: `quantitative`, `temporal`, `ordinal` or `nominal`.
- Add a `title` and axis titles (`"axis": { "title": "Revenue (EUR)" }`). Use `"width": "container"` so the chart fills the space.
- Keep it to one idea per chart. More than about seven colors: aggregate or facet instead.

## Recipes

- Bar: `"mark": "bar"`, x nominal (sorted with `"sort": "-y"`), y quantitative.
- Line over time: `"mark": { "type": "line", "point": true }`, x temporal, y quantitative, `color` nominal for several series.
- Stacked area: `"mark": "area"`, y with `"stack": "zero"`.
- Scatter: `"mark": "point"`, two quantitative axes, optional `size`/`color`.
- Share of a whole: `"mark": { "type": "arc", "innerRadius": 50 }` with `theta` quantitative and `color` nominal (only for up to five categories).
- Tooltips: add `"tooltip": [ { "field": "month", "type": "temporal" }, { "field": "revenue", "type": "quantitative" } ]`.

## Checking a spec

Save the spec to a file and check it before answering:

```bash
python3 ~/.otomo/skills/vega-lite-chart/scripts/check_spec.py chart.json
python3 ~/.otomo/skills/vega-lite-chart/scripts/check_spec.py chart.json --html chart.html
```

The checker reports JSON errors, a missing or wrong `$schema`, missing marks, external data and encoding fields that are not in the data. `--html` writes a standalone page that loads Vega from a CDN (it needs network access to display). For a static image in a document or slide, draw the chart with matplotlib instead.
