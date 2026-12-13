#!/usr/bin/env python3
"""Render a Markdown file to PDF with reportlab.

Usage: md_to_pdf.py INPUT.md OUTPUT.pdf [--title T] [--author A] [--page-size A4|letter] [--no-page-numbers]
"""
import argparse
import os
import re
import sys
from xml.sax.saxutils import escape

from reportlab.lib import colors
from reportlab.lib.pagesizes import A4, letter
from reportlab.lib.styles import ParagraphStyle, getSampleStyleSheet
from reportlab.lib.units import inch, mm
from reportlab.platypus import HRFlowable, Image, PageBreak, Paragraph, Preformatted, SimpleDocTemplate, Spacer, Table, TableStyle

INLINE = re.compile(r"(\*\*(?P<b>.+?)\*\*|__(?P<b2>.+?)__|`(?P<c>[^`]+)`|\[(?P<lt>[^\]]+)\]\((?P<lu>[^)\s]+)\)|\*(?P<i>[^*]+)\*|(?<!\w)_(?P<i2>[^_]+)_(?!\w))")
LIST_ITEM = re.compile(r"^(?P<indent>\s*)(?P<marker>[-*+]|\d+[.)])\s+(?P<text>.*)$")
IMAGE = re.compile(r"^!\[(?P<alt>[^\]|]*)(?:\|(?P<width>[\d.]+)in)?\]\((?P<path>[^)]+)\)\s*$")


def parse_blocks(text):
    lines = text.replace("\r\n", "\n").split("\n")
    blocks, i = [], 0
    while i < len(lines):
        line, stripped = lines[i], lines[i].strip()
        if not stripped:
            i += 1
            continue
        if stripped.startswith("```"):
            body = []
            i += 1
            while i < len(lines) and not lines[i].strip().startswith("```"):
                body.append(lines[i])
                i += 1
            blocks.append(("code", "\n".join(body)))
            i += 1
            continue
        if stripped == "<!-- pagebreak -->":
            blocks.append(("pagebreak",))
            i += 1
            continue
        if re.match(r"^(-{3,}|\*{3,}|_{3,})$", stripped):
            blocks.append(("hr",))
            i += 1
            continue
        heading = re.match(r"^(#{1,6})\s+(.*?)\s*#*$", stripped)
        if heading:
            blocks.append(("heading", len(heading.group(1)), heading.group(2)))
            i += 1
            continue
        image = IMAGE.match(stripped)
        if image:
            blocks.append(("image", image.group("alt"), image.group("path"), float(image.group("width") or 6)))
            i += 1
            continue
        if stripped.startswith("|") and i + 1 < len(lines) and re.match(r"^\s*\|?\s*:?-{2,}", lines[i + 1]):
            rows = []
            while i < len(lines) and lines[i].strip().startswith("|"):
                if not re.match(r"^\s*\|?\s*:?-{2,}", lines[i]):
                    rows.append([c.strip() for c in lines[i].strip().strip("|").split("|")])
                i += 1
            blocks.append(("table", rows))
            continue
        if stripped.startswith(">"):
            body = []
            while i < len(lines) and lines[i].strip().startswith(">"):
                body.append(lines[i].strip()[1:].strip())
                i += 1
            blocks.append(("quote", " ".join(body)))
            continue
        if LIST_ITEM.match(line):
            items = []
            while i < len(lines) and lines[i].strip():
                match = LIST_ITEM.match(lines[i])
                if match:
                    level = len(match.group("indent").replace("\t", "    ")) // 2
                    items.append([min(level, 2), match.group("marker")[0] not in "-*+", match.group("text")])
                elif items:
                    items[-1][2] += " " + lines[i].strip()
                i += 1
            blocks.append(("list", items))
            continue
        body = [stripped]
        i += 1
        while i < len(lines) and lines[i].strip() and not re.match(r"^(#{1,6}\s|```|>|\|)", lines[i].strip()) and not LIST_ITEM.match(lines[i]):
            body.append(lines[i].strip())
            i += 1
        blocks.append(("para", " ".join(body)))
    return blocks


def inline(text):
    """Markdown inline syntax to reportlab's paragraph markup (everything else escaped)."""
    out, pos = [], 0
    for match in INLINE.finditer(text):
        out.append(escape(text[pos:match.start()]))
        if match.group("b") or match.group("b2"):
            out.append(f"<b>{escape(match.group('b') or match.group('b2'))}</b>")
        elif match.group("c"):
            out.append(f'<font face="Courier">{escape(match.group("c"))}</font>')
        elif match.group("lt"):
            out.append(f'<link href="{escape(match.group("lu"), {chr(34): "&quot;"})}" color="#1a56db"><u>{escape(match.group("lt"))}</u></link>')
        else:
            out.append(f"<i>{escape(match.group('i') or match.group('i2'))}</i>")
        pos = match.end()
    out.append(escape(text[pos:]))
    return "".join(out)


def list_paragraphs(items, body):
    """List items as paragraphs with their own bullets; numbering restarts per level."""
    counters, out = [0, 0, 0], []
    for level, ordered, text in items:
        counters[level] += 1
        for deeper in range(level + 1, 3):
            counters[deeper] = 0
        bullet = f"{counters[level]}." if ordered else ("\u2022" if level % 2 == 0 else "\u2013")
        style = ParagraphStyle(f"List{level}", parent=body, leftIndent=18 + 16 * level, bulletIndent=6 + 16 * level, spaceAfter=2)
        out.append(Paragraph(inline(text), style, bulletText=bullet))
    return out


def convert(source, target, title=None, author=None, page_size="A4", page_numbers=True):
    with open(source, encoding="utf-8") as handle:
        blocks = parse_blocks(handle.read())
    base = os.path.dirname(os.path.abspath(source))
    styles = getSampleStyleSheet()
    styles["BodyText"].spaceAfter = 6
    styles["BodyText"].leading = 14
    code_style = ParagraphStyle("CodeBlock", parent=styles["Code"], fontSize=8.5, leading=11, backColor=colors.HexColor("#f4f4f5"),
                                borderPadding=6, leftIndent=6, rightIndent=6, spaceBefore=4, spaceAfter=8)
    quote_style = ParagraphStyle("Quote", parent=styles["BodyText"], leftIndent=18, textColor=colors.HexColor("#52525b"), fontName="Helvetica-Oblique")
    caption_style = ParagraphStyle("Caption", parent=styles["BodyText"], fontSize=9, textColor=colors.HexColor("#52525b"), alignment=1)
    size = letter if page_size.lower() == "letter" else A4
    document = SimpleDocTemplate(target, pagesize=size, title=title or "", author=author or "",
                                 leftMargin=20 * mm, rightMargin=20 * mm, topMargin=20 * mm, bottomMargin=20 * mm)
    width = size[0] - 40 * mm
    story = []
    for block in blocks:
        kind = block[0]
        if kind == "heading":
            story.append(Paragraph(inline(block[2]), styles[f"Heading{min(block[1], 3)}"]))
        elif kind == "para":
            story.append(Paragraph(inline(block[1]), styles["BodyText"]))
        elif kind == "list":
            story.extend(list_paragraphs(block[1], styles["BodyText"]))
            story.append(Spacer(1, 4))
        elif kind == "code":
            story.append(Preformatted(block[1], code_style))
        elif kind == "quote":
            story.append(Paragraph(inline(block[1]), quote_style))
        elif kind == "hr":
            story.append(HRFlowable(width="100%", color=colors.HexColor("#d4d4d8"), spaceBefore=6, spaceAfter=6))
        elif kind == "pagebreak":
            story.append(PageBreak())
        elif kind == "table":
            rows = block[1]
            columns = max(len(r) for r in rows)
            cell = ParagraphStyle("Cell", parent=styles["BodyText"], fontSize=9, leading=11, spaceAfter=0)
            head = ParagraphStyle("Head", parent=cell, fontName="Helvetica-Bold")
            data = [[Paragraph(inline(r[c] if c < len(r) else ""), head if n == 0 else cell) for c in range(columns)] for n, r in enumerate(rows)]
            table = Table(data, colWidths=[width / columns] * columns, repeatRows=1)
            table.setStyle(TableStyle([
                ("BACKGROUND", (0, 0), (-1, 0), colors.HexColor("#e4e4e7")),
                ("GRID", (0, 0), (-1, -1), 0.5, colors.HexColor("#d4d4d8")),
                ("ROWBACKGROUNDS", (0, 1), (-1, -1), [colors.white, colors.HexColor("#fafafa")]),
                ("VALIGN", (0, 0), (-1, -1), "TOP"),
            ]))
            story.extend([table, Spacer(1, 8)])
        elif kind == "image":
            path = block[2] if os.path.isabs(block[2]) else os.path.join(base, block[2])
            if not os.path.exists(path):
                print(f"warning: image not found: {block[2]}", file=sys.stderr)
                continue
            image = Image(path)
            scale = min(block[3] * inch, width) / image.imageWidth
            image.drawWidth, image.drawHeight = image.imageWidth * scale, image.imageHeight * scale
            story.append(image)
            if block[1]:
                story.append(Paragraph(inline(block[1]), caption_style))
    if not story:
        story.append(Paragraph("", styles["BodyText"]))

    def decorate(canvas, doc):
        canvas.saveState()
        canvas.setFont("Helvetica", 8)
        canvas.setFillColor(colors.HexColor("#71717a"))
        if title:
            canvas.drawString(20 * mm, size[1] - 12 * mm, title)
        if page_numbers:
            canvas.drawRightString(size[0] - 20 * mm, 12 * mm, str(doc.page))
        canvas.restoreState()

    document.build(story, onFirstPage=decorate, onLaterPages=decorate)
    return document.page


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("input")
    parser.add_argument("output")
    parser.add_argument("--title")
    parser.add_argument("--author")
    parser.add_argument("--page-size", default="A4", choices=["A4", "a4", "letter", "Letter"])
    parser.add_argument("--no-page-numbers", action="store_true")
    args = parser.parse_args()
    pages = convert(args.input, args.output, args.title, args.author, args.page_size, not args.no_page_numbers)
    print(f"Wrote {args.output} ({pages} page{'s' if pages != 1 else ''})")


if __name__ == "__main__":
    main()
