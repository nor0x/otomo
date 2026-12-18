---
name: pdf-report
description: Create a styled PDF report from markdown. Use when the user asks for a PDF report.
license: Apache-2.0
allowed-tools: [shell, write_file]
metadata:
  author: otomo tests
  version: "1.0"
---
# PDF report

1. Write the report as markdown in `workspace/report.md`.
2. Run `python3 ~/.otomo/skills/pdf-report/scripts/build.py workspace/report.md workspace/report.pdf`.
3. Follow the style guide in `references/style.md`.
