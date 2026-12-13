---
name: pdf
description: Create PDF documents and reports from Markdown with reportlab, and read or merge existing PDFs. Use when the user asks for a PDF, a printable report, or a document to send that does not need editing.
---

# PDF documents

Write the content as Markdown, then render it:

```bash
python3 ~/.otomo/skills/pdf/scripts/md_to_pdf.py report.md report.pdf --title "Quarterly report"
```

Options: `--title` (document title, also the running header), `--author`, `--page-size A4|letter` (default A4), `--no-page-numbers`.

## Supported Markdown

- Headings `#` to `###` (deeper levels render like `###`), paragraphs with **bold**, *italic*, `code` and [links](https://example.com).
- Bullet and numbered lists (nested by indenting), block quotes (`>`), fenced code blocks.
- Pipe tables (first row is the header; long tables repeat the header on each page).
- Images on their own line: `![Caption](chart.png)` or `![Caption|3in](logo.png)`; paths are relative to the Markdown file. Make charts with matplotlib first (`plt.savefig("chart.png", dpi=200, bbox_inches="tight")`).
- `<!-- pagebreak -->` on its own line starts a new page.

## Other PDF tasks

- Inspect a PDF: `python3 ~/.otomo/skills/pdf/scripts/pdf_info.py file.pdf` prints the page count, title and the text of the first pages (simple text extraction; scanned PDFs have no text).
- Merging, splitting or form filling need `pypdf`: install it with `pip install --user pypdf` if the sandbox has network access.

## Workflow

1. Write `report.md`, render it, and check the script printed `Wrote report.pdf (N pages)`.
2. Publish the PDF (e.g. `publish_artifact` with kind `pdf`) or tell the user where it is.
