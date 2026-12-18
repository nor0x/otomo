#!/usr/bin/env python3
"""Convert a Markdown file to a Word document (.docx) with python-docx.

Usage: md_to_docx.py INPUT.md OUTPUT.docx [--reference REF.docx] [--title TITLE] [--title-from-h1] [--toc]
"""
import argparse
import os
import re
import sys

import docx
from docx.enum.text import WD_BREAK
from docx.oxml import OxmlElement
from docx.oxml.ns import qn
from docx.shared import Inches, Pt, RGBColor

INLINE = re.compile(r"(\*\*(?P<b>.+?)\*\*|__(?P<b2>.+?)__|`(?P<c>[^`]+)`|\[(?P<lt>[^\]]+)\]\((?P<lu>[^)\s]+)\)|\*(?P<i>[^*]+)\*|(?<!\w)_(?P<i2>[^_]+)_(?!\w))")
LIST_ITEM = re.compile(r"^(?P<indent>\s*)(?P<marker>[-*+]|\d+[.)])\s+(?P<text>.*)$")
IMAGE = re.compile(r"^!\[(?P<alt>[^\]|]*)(?:\|(?P<width>[\d.]+)in)?\]\((?P<path>[^)]+)\)\s*$")


def parse_blocks(text):
    """Split Markdown into blocks: heading, para, list, code, quote, table, image, pagebreak."""
    lines = text.replace("\r\n", "\n").split("\n")
    blocks, i = [], 0
    while i < len(lines):
        line = lines[i]
        stripped = line.strip()
        if not stripped:
            i += 1
            continue
        if stripped.startswith("```"):
            lang, body = stripped[3:].strip(), []
            i += 1
            while i < len(lines) and not lines[i].strip().startswith("```"):
                body.append(lines[i])
                i += 1
            blocks.append(("code", lang, "\n".join(body)))
            i += 1
            continue
        if stripped == "<!-- pagebreak -->":
            blocks.append(("pagebreak",))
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
                    items.append([min(level, 2), not match.group("marker")[0] in "-*+", match.group("text")])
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


def add_hyperlink(paragraph, text, url):
    part = paragraph.part
    rel_id = part.relate_to(url, "http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink", is_external=True)
    link = OxmlElement("w:hyperlink")
    link.set(qn("r:id"), rel_id)
    run = OxmlElement("w:r")
    props = OxmlElement("w:rPr")
    color = OxmlElement("w:color")
    color.set(qn("w:val"), "0563C1")
    underline = OxmlElement("w:u")
    underline.set(qn("w:val"), "single")
    props.append(color)
    props.append(underline)
    run.append(props)
    node = OxmlElement("w:t")
    node.text = text
    node.set(qn("xml:space"), "preserve")
    run.append(node)
    link.append(run)
    paragraph._p.append(link)


def add_inline(paragraph, text):
    pos = 0
    for match in INLINE.finditer(text):
        if match.start() > pos:
            paragraph.add_run(text[pos:match.start()])
        if match.group("b") or match.group("b2"):
            paragraph.add_run(match.group("b") or match.group("b2")).bold = True
        elif match.group("c"):
            run = paragraph.add_run(match.group("c"))
            run.font.name = "Consolas"
            run.font.color.rgb = RGBColor(0x40, 0x40, 0x40)
        elif match.group("lt"):
            add_hyperlink(paragraph, match.group("lt"), match.group("lu"))
        else:
            paragraph.add_run(match.group("i") or match.group("i2")).italic = True
        pos = match.end()
    if pos < len(text):
        paragraph.add_run(text[pos:])


def style_or(document, *names):
    for name in names:
        try:
            return document.styles[name]
        except KeyError:
            continue
    return None


def add_toc(document):
    """A TOC field; Word fills it in when the document is opened (or on "Update field")."""
    paragraph = document.add_paragraph()

    def field_char(kind):
        char = OxmlElement("w:fldChar")
        char.set(qn("w:fldCharType"), kind)
        paragraph.add_run()._r.append(char)

    field_char("begin")
    instr = OxmlElement("w:instrText")
    instr.set(qn("xml:space"), "preserve")
    instr.text = 'TOC \\o "1-3" \\h \\z \\u'
    paragraph.add_run()._r.append(instr)
    field_char("separate")
    paragraph.add_run("Right-click to update the table of contents.")
    field_char("end")


def convert(source, target, reference=None, title=None, title_from_h1=False, toc=False):
    with open(source, encoding="utf-8") as handle:
        blocks = parse_blocks(handle.read())
    base = os.path.dirname(os.path.abspath(source))
    document = docx.Document(reference) if reference else docx.Document()
    if reference:
        body = document.element.body
        for child in list(body):
            if child.tag != qn("w:sectPr"):
                body.remove(child)
    if title:
        document.core_properties.title = title
    first_heading = True
    for block in blocks:
        kind = block[0]
        if kind == "heading":
            level, text = block[1], block[2]
            if first_heading and level == 1 and title_from_h1:
                paragraph = document.add_paragraph(style=style_or(document, "Title"))
                add_inline(paragraph, text)
                if not title:
                    document.core_properties.title = text
            else:
                paragraph = document.add_heading(level=min(level, 6))
                add_inline(paragraph, text)
            if first_heading and toc:
                add_toc(document)
            first_heading = False
        elif kind == "para":
            add_inline(document.add_paragraph(), block[1])
        elif kind == "list":
            for level, ordered, text in block[1]:
                base_name = "List Number" if ordered else "List Bullet"
                name = base_name if level == 0 else f"{base_name} {level + 1}"
                add_inline(document.add_paragraph(style=style_or(document, name, base_name, "List Paragraph")), text)
        elif kind == "code":
            for code_line in block[2].split("\n") or [""]:
                paragraph = document.add_paragraph()
                paragraph.paragraph_format.space_after = Pt(0)
                run = paragraph.add_run(code_line)
                run.font.name = "Consolas"
                run.font.size = Pt(9)
        elif kind == "quote":
            add_inline(document.add_paragraph(style=style_or(document, "Quote", "Intense Quote")), block[1])
        elif kind == "table":
            rows = block[1]
            columns = max(len(r) for r in rows)
            table = document.add_table(rows=len(rows), cols=columns)
            grid = style_or(document, "Light Grid Accent 1", "Table Grid")
            if grid is not None:
                table.style = grid
            for r, row in enumerate(rows):
                for c in range(columns):
                    cell = table.cell(r, c)
                    cell.text = ""
                    add_inline(cell.paragraphs[0], row[c] if c < len(row) else "")
                    if r == 0:
                        for run in cell.paragraphs[0].runs:
                            run.bold = True
            document.add_paragraph()
        elif kind == "image":
            path = block[2] if os.path.isabs(block[2]) else os.path.join(base, block[2])
            if not os.path.exists(path):
                print(f"warning: image not found: {block[2]}", file=sys.stderr)
                continue
            document.add_picture(path, width=Inches(block[3]))
            if block[1]:
                document.add_paragraph(block[1], style=style_or(document, "Caption"))
        elif kind == "pagebreak":
            document.add_paragraph().add_run().add_break(WD_BREAK.PAGE)
    document.save(target)


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("input")
    parser.add_argument("output")
    parser.add_argument("--reference", help="a .docx whose styles and page setup are used")
    parser.add_argument("--title")
    parser.add_argument("--title-from-h1", action="store_true", help="render the first level-1 heading with the Title style")
    parser.add_argument("--toc", action="store_true", help="insert a table of contents after the first heading")
    args = parser.parse_args()
    if not args.output.lower().endswith(".docx"):
        parser.error("the output must end with .docx")
    convert(args.input, args.output, args.reference, args.title, args.title_from_h1, args.toc)
    print(f"Wrote {args.output}")


if __name__ == "__main__":
    main()
