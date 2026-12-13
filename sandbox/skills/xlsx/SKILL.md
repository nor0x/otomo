---
name: xlsx
description: Create Excel workbooks (.xlsx) with formatted tables, formulas and charts using openpyxl, and read existing spreadsheets. Use when the user asks for an Excel file, a spreadsheet, or tabular data to download.
---

# Excel workbooks (.xlsx)

Describe the workbook as JSON and build it with the script, or convert a CSV file directly:

```bash
python3 ~/.otomo/skills/xlsx/scripts/build_xlsx.py workbook.json sales.xlsx
python3 ~/.otomo/skills/xlsx/scripts/build_xlsx.py data.csv data.xlsx
```

## Workbook JSON

```json
{
  "sheets": [
    {
      "name": "Sales",
      "columns": [
        { "header": "Region", "width": 18 },
        { "header": "Revenue", "format": "#,##0.00" },
        { "header": "Share", "format": "0.0%" }
      ],
      "rows": [
        ["Europe", 1200.5, "=B2/SUM(B$2:B$4)"],
        ["Americas", 980, "=B3/SUM(B$2:B$4)"],
        ["Asia", 640.25, "=B4/SUM(B$2:B$4)"]
      ],
      "totals": { "label": "Total", "sum": ["Revenue"] },
      "chart": { "type": "bar", "title": "Revenue by region", "categories": "Region", "values": ["Revenue"] }
    }
  ]
}
```

- Strings starting with `=` are formulas (use English function names and `,` separators). Dates are written as ISO strings (`"2026-03-31"`) and become real dates.
- `format` is an Excel number format; `width` is in characters (otherwise fitted to the content).
- Headers are bold with a fill, the header row is frozen and filtered.
- `totals` adds a bold row with `SUM` formulas for the named columns.
- `chart.type` is `bar`, `column`, `line` or `pie`; it is placed to the right of the table.

Excel computes formulas when the file is opened; openpyxl does not. If you need the values (to report them), compute them in Python as well.

## Reading workbooks

```bash
python3 ~/.otomo/skills/xlsx/scripts/inspect_xlsx.py file.xlsx --rows 20
```

prints each sheet's size and its first rows (formulas as written). For analysis load the file with pandas (`pd.read_excel(path, sheet_name=None)`).

Publish the result (e.g. `publish_artifact` with kind `xlsx`) or tell the user its path.
