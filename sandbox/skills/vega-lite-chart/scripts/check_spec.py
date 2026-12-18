#!/usr/bin/env python3
"""Check a Vega-Lite v5 spec for common mistakes; optionally write a standalone HTML page.

Usage: check_spec.py SPEC.json [--html OUTPUT.html] [--allow-url]
Exit code 1 when there are problems.
"""
import argparse
import html
import json
import sys

VIEW_KEYS = ("mark", "layer", "concat", "hconcat", "vconcat", "facet", "repeat")
ENCODING_TYPES = {"quantitative", "temporal", "ordinal", "nominal", "geojson"}
PAGE = """<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>{title}</title>
<script src="https://cdn.jsdelivr.net/npm/vega@5.30.0"></script>
<script src="https://cdn.jsdelivr.net/npm/vega-lite@5.21.0"></script>
<script src="https://cdn.jsdelivr.net/npm/vega-embed@6.26.0"></script>
<style>body {{ font-family: system-ui, sans-serif; margin: 2rem; }} #chart {{ width: 100%; }}</style>
</head>
<body>
<div id="chart"></div>
<script type="application/json" id="spec">{spec}</script>
<script>
  const spec = JSON.parse(document.getElementById("spec").textContent);
  vegaEmbed("#chart", spec, {{ actions: {{ export: true, source: false, compiled: false, editor: false }} }});
</script>
</body>
</html>
"""


def fields_in(encoding):
    for channel, definition in (encoding or {}).items():
        definitions = definition if isinstance(definition, list) else [definition]
        for item in definitions:
            if isinstance(item, dict):
                yield channel, item


def check_view(view, data_fields, problems, path, allow_url):
    data = view.get("data")
    if isinstance(data, dict):
        if "url" in data and not allow_url:
            problems.append(f"{path}data.url: inline the data as data.values; the viewer does not fetch URLs")
        if isinstance(data.get("values"), list):
            rows = [r for r in data["values"] if isinstance(r, dict)]
            if not rows:
                problems.append(f"{path}data.values: no rows")
            data_fields = set().union(*(r.keys() for r in rows)) if rows else set()
    derived = set()
    for transform in view.get("transform", []) or []:
        if isinstance(transform, dict):
            for key in ("as", "groupby"):
                value = transform.get(key)
                derived.update(value if isinstance(value, list) else [value] if isinstance(value, str) else [])
            for aggregate in transform.get("aggregate", []) or []:
                if isinstance(aggregate, dict) and aggregate.get("as"):
                    derived.add(aggregate["as"])
            if transform.get("fold"):
                derived.update(transform.get("as") or ["key", "value"])
    known = None if data_fields is None else data_fields | derived
    for channel, definition in fields_in(view.get("encoding")):
        field = definition.get("field")
        if field is None:
            continue
        if "type" not in definition and "aggregate" not in definition and "timeUnit" not in definition:
            problems.append(f"{path}encoding.{channel}: add a type (quantitative, temporal, ordinal or nominal)")
        elif "type" in definition and definition["type"] not in ENCODING_TYPES:
            problems.append(f"{path}encoding.{channel}.type: '{definition['type']}' is not a Vega-Lite type")
        root = field.split(".")[0].replace("\\", "") if isinstance(field, str) else field
        if known is not None and isinstance(root, str) and root not in known and field not in known:
            problems.append(f"{path}encoding.{channel}.field: '{field}' is not in the data (fields: {', '.join(sorted(known)) or 'none'})")
    for key in ("layer", "concat", "hconcat", "vconcat"):
        for index, child in enumerate(view.get(key, []) or []):
            if isinstance(child, dict):
                check_view(child, data_fields, problems, f"{path}{key}[{index}].", allow_url)
    if isinstance(view.get("spec"), dict):
        check_view(view["spec"], data_fields, problems, f"{path}spec.", allow_url)


def check(spec, allow_url=False):
    problems = []
    if not isinstance(spec, dict):
        return ["the spec must be a JSON object"]
    schema = spec.get("$schema", "")
    if "vega-lite" not in schema:
        problems.append('$schema: set "https://vega.github.io/schema/vega-lite/v5.json"')
    elif "/v5" not in schema:
        problems.append(f"$schema: use Vega-Lite v5, not {schema}")
    if not any(key in spec for key in VIEW_KEYS):
        problems.append("the spec has no mark (or layer/concat/facet/repeat)")
    if "data" not in spec and not any(isinstance(c, dict) and "data" in c for k in ("layer", "concat", "hconcat", "vconcat") for c in spec.get(k, []) or []):
        problems.append("data: add inline data as data.values")
    check_view(spec, None, problems, "", allow_url)
    return problems


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("spec")
    parser.add_argument("--html", help="write a standalone HTML page that renders the chart")
    parser.add_argument("--allow-url", action="store_true", help="accept data.url")
    args = parser.parse_args()
    try:
        with open(args.spec, encoding="utf-8") as handle:
            spec = json.load(handle)
    except json.JSONDecodeError as error:
        print(f"invalid JSON: {error}")
        sys.exit(1)
    problems = check(spec, args.allow_url)
    for problem in problems:
        print(f"- {problem}")
    if problems:
        sys.exit(1)
    print("The spec looks valid.")
    if args.html:
        title = spec.get("title") if isinstance(spec.get("title"), str) else (spec.get("title") or {}).get("text", "Chart") if isinstance(spec.get("title"), dict) else "Chart"
        embedded = json.dumps(spec).replace("</", "<\\/")
        with open(args.html, "w", encoding="utf-8") as handle:
            handle.write(PAGE.format(title=html.escape(str(title)), spec=embedded))
        print(f"Wrote {args.html}")


if __name__ == "__main__":
    main()
