#!/usr/bin/env python3
"""Build a PowerPoint deck from a JSON outline, or print the outline of an existing deck.

Usage: build_pptx.py OUTLINE.json OUTPUT.pptx [--template MASTER.pptx]
       build_pptx.py --outline DECK.pptx
"""
import argparse
import json
import os
import sys

from pptx import Presentation
from pptx.util import Emu, Inches, Pt

LAYOUT_NAMES = {
    "title": ["Title Slide"],
    "closing": ["Title Slide"],
    "bullets": ["Title and Content"],
    "section": ["Section Header"],
    "two-column": ["Two Content"],
    "image": ["Title Only"],
    "table": ["Title Only"],
}
FALLBACK_INDEX = {"title": 0, "closing": 0, "bullets": 1, "section": 2, "two-column": 3, "image": 5, "table": 5}


def layout_for(presentation, kind):
    by_name = {layout.name: layout for layout in presentation.slide_layouts}
    for name in LAYOUT_NAMES.get(kind, []):
        if name in by_name:
            return by_name[name]
    layouts = presentation.slide_layouts
    return layouts[min(FALLBACK_INDEX.get(kind, 1), len(layouts) - 1)]


def body_placeholders(slide):
    return [p for p in slide.placeholders if p.placeholder_format.idx != 0 and p.placeholder_format.type not in (15, 16, 13)]  # not date/footer/slide number


def flatten(items, level=0):
    """Nested lists to (level, text) pairs: a nested list indents its items one level."""
    for item in items:
        if isinstance(item, list):
            yield from flatten(item, min(level + 1, 4))
        else:
            yield level, str(item)


def fill_bullets(frame, items):
    for index, (level, text) in enumerate(flatten(items)):
        paragraph = frame.paragraphs[0] if index == 0 else frame.add_paragraph()
        paragraph.text = text
        paragraph.level = level


def set_title(slide, text):
    if slide.shapes.title is not None and text:
        slide.shapes.title.text = text


def content_box(presentation):
    """The area below the title on a Title Only slide."""
    width, height = presentation.slide_width, presentation.slide_height
    left, top = int(width * 0.06), int(height * 0.22)
    return left, top, width - 2 * left, int(height * 0.70)


def add_slide(presentation, spec, base):
    kind = spec.get("layout", "bullets")
    slide = presentation.slides.add_slide(layout_for(presentation, kind))
    set_title(slide, spec.get("title", ""))
    bodies = body_placeholders(slide)
    if kind in ("title", "closing", "section"):
        if bodies and spec.get("subtitle"):
            bodies[0].text = spec["subtitle"]
    elif kind == "two-column":
        for placeholder, items in zip(bodies[:2], (spec.get("left", []), spec.get("right", []))):
            fill_bullets(placeholder.text_frame, items)
    elif kind == "image":
        path = spec.get("image", "")
        path = path if os.path.isabs(path) else os.path.join(base, path)
        if os.path.exists(path):
            left, top, width, height = content_box(presentation)
            picture = slide.shapes.add_picture(path, left, top)
            scale = min(width / picture.width, height / picture.height, 1.0)
            picture.width, picture.height = int(picture.width * scale), int(picture.height * scale)
            picture.left = int(left + (width - picture.width) / 2)
        else:
            print(f"warning: image not found: {spec.get('image')}", file=sys.stderr)
    elif kind == "table":
        table_spec = spec.get("table", {})
        header, rows = table_spec.get("header", []), table_spec.get("rows", [])
        columns = max([len(header)] + [len(r) for r in rows]) if (header or rows) else 0
        if columns:
            left, top, width, height = content_box(presentation)
            count = len(rows) + (1 if header else 0)
            shape = slide.shapes.add_table(count, columns, left, top, width, Emu(min(height, Inches(0.4) * count)))
            table = shape.table
            all_rows = ([header] if header else []) + rows
            for r, row in enumerate(all_rows):
                for c in range(columns):
                    cell = table.cell(r, c)
                    cell.text = str(row[c]) if c < len(row) else ""
                    for paragraph in cell.text_frame.paragraphs:
                        paragraph.font.size = Pt(14)
    else:
        if bodies:
            fill_bullets(bodies[0].text_frame, spec.get("bullets", []))
    for placeholder in body_placeholders(slide):
        if not placeholder.has_text_frame or not placeholder.text_frame.text:
            placeholder._element.getparent().remove(placeholder._element)
    if spec.get("notes"):
        slide.notes_slide.notes_text_frame.text = spec["notes"]


def build(outline_path, output, template=None):
    with open(outline_path, encoding="utf-8") as handle:
        outline = json.load(handle)
    presentation = Presentation(template) if template else Presentation()
    if not template:
        presentation.slide_width, presentation.slide_height = Inches(13.333), Inches(7.5)
    base = os.path.dirname(os.path.abspath(outline_path))
    if outline.get("title"):
        add_slide(presentation, {"layout": "title", "title": outline["title"], "subtitle": outline.get("subtitle")}, base)
    for spec in outline.get("slides", []):
        add_slide(presentation, spec, base)
    presentation.save(output)
    return len(presentation.slides)


def print_outline(path):
    presentation = Presentation(path)
    for number, slide in enumerate(presentation.slides, 1):
        title = slide.shapes.title.text if slide.shapes.title is not None else ""
        print(f"## {number}. {title}")
        for shape in slide.shapes:
            if shape.has_text_frame and shape != slide.shapes.title:
                for paragraph in shape.text_frame.paragraphs:
                    if paragraph.text.strip():
                        print("  " * paragraph.level + "- " + paragraph.text)
            if shape.has_table:
                for row in shape.table.rows:
                    print("  | " + " | ".join(cell.text for cell in row.cells) + " |")
        if slide.has_notes_slide and slide.notes_slide.notes_text_frame.text.strip():
            print("  notes: " + slide.notes_slide.notes_text_frame.text.strip())


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("input")
    parser.add_argument("output", nargs="?")
    parser.add_argument("--template", help="a .pptx whose master and layouts are used")
    parser.add_argument("--outline", action="store_true", help="print the outline of the deck INPUT")
    args = parser.parse_args()
    if args.outline:
        print_outline(args.input)
        return
    if not args.output or not args.output.lower().endswith(".pptx"):
        parser.error("give an output path ending with .pptx")
    slides = build(args.input, args.output, args.template)
    print(f"Wrote {args.output} ({slides} slides)")


if __name__ == "__main__":
    main()
