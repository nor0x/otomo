---
name: docx
description: Create Word documents (.docx) from Markdown with python-docx, optionally styled by a reference document. Use when the user asks for a Word document, a .docx file, or an editable report or letter.
---

# Word documents (.docx)

Write the content as Markdown, then convert it with the script. Do not hand-build XML.

```bash
python3 ~/.otomo/skills/docx/scripts/md_to_docx.py report.md report.docx --title "Quarterly report"
```

Options:

- `--reference styles.docx`: take page setup, fonts and styles from an existing document (its content is dropped). Use it when the user gives a template or company document. An output type template, if there is one, is in `~/.otomo/templates/`.
- `--title`: sets the document title property (shown by Word in the title bar and file info).
- `--toc`: inserts a table of contents field after the first heading; Word fills it when the document is opened.

## Supported Markdown

- Headings `#` to `######` (Heading 1–6 styles; a leading `# Title` becomes the Title style when `--title-from-h1` is given).
- Paragraphs with **bold**, *italic*, `code` and [links](https://example.com).
- Bullet and numbered lists, nested by indenting two or four spaces.
- Pipe tables (the first row is the header).
- Fenced code blocks (monospace), block quotes (`>`).
- Images on their own line: `![Caption](chart.png)` (paths relative to the Markdown file; 6 inches wide by default, `![Caption|3in](logo.png)` sets the width).
- A line with only `<!-- pagebreak -->` starts a new page.

## Workflow

1. Draft the Markdown in the workspace (e.g. `report.md`). Make charts as PNG files first if needed (matplotlib is installed).
2. Run the script and check that it printed `Wrote report.docx`.
3. To verify, read it back: `python3 -c "import docx; d = docx.Document('report.docx'); print(len(d.paragraphs), 'paragraphs')"`.
4. Publish the file (e.g. `publish_artifact` with kind `docx`) or tell the user its path.

To edit an existing .docx, open it with python-docx (`docx.Document(path)`), change paragraphs or tables, and save under a new name. Keep the user's original file unchanged.
