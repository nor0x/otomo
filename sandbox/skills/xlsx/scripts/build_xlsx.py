#!/usr/bin/env python3
"""Build a formatted Excel workbook from a JSON description or a CSV file.

Usage: build_xlsx.py INPUT.json|INPUT.csv OUTPUT.xlsx
"""
import argparse
import csv
import datetime
import json
import re

from openpyxl import Workbook
from openpyxl.chart import BarChart, LineChart, PieChart, Reference
from openpyxl.styles import Alignment, Border, Font, PatternFill, Side
from openpyxl.utils import get_column_letter

HEADER_FILL = PatternFill("solid", fgColor="DCE6F1")
THIN = Side(style="thin", color="BFBFBF")
DATE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
DATETIME = re.compile(r"^\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}(:\d{2})?$")


def cell_value(value):
    if isinstance(value, str):
        if DATE.match(value):
            return datetime.date.fromisoformat(value)
        if DATETIME.match(value):
            return datetime.datetime.fromisoformat(value.replace(" ", "T"))
    return value


def number(text):
    """CSV text to int/float when it is one."""
    try:
        return int(text) if re.fullmatch(r"-?\d+", text) else float(text) if re.fullmatch(r"-?\d*\.\d+(e-?\d+)?", text, re.I) else text
    except ValueError:
        return text


def add_sheet(workbook, spec, first):
    sheet = workbook.active if first else workbook.create_sheet()
    sheet.title = str(spec.get("name", "Sheet1"))[:31]
    columns = [c if isinstance(c, dict) else {"header": str(c)} for c in spec.get("columns", [])]
    rows = spec.get("rows", [])
    width = max([len(columns)] + [len(r) for r in rows]) if (columns or rows) else 0
    if columns:
        sheet.append([c.get("header", "") for c in columns])
        for cell in sheet[1]:
            cell.font = Font(bold=True)
            cell.fill = HEADER_FILL
            cell.alignment = Alignment(vertical="center")
            cell.border = Border(bottom=THIN)
    for row in rows:
        sheet.append([cell_value(v) for v in row])
    start = 2 if columns else 1
    last = sheet.max_row

    totals = spec.get("totals")
    if totals and columns and last >= start:
        names = [c.get("header") for c in columns]
        row = [totals.get("label", "Total")] + [None] * (width - 1)
        for name in totals.get("sum", []):
            if name in names:
                index = names.index(name)
                letter = get_column_letter(index + 1)
                row[index] = f"=SUM({letter}{start}:{letter}{last})"
        sheet.append(row)
        for cell in sheet[sheet.max_row]:
            cell.font = Font(bold=True)
            cell.border = Border(top=THIN)

    for index, column in enumerate(columns, 1):
        if column.get("format"):
            for (cell,) in sheet.iter_rows(min_row=start, max_row=sheet.max_row, min_col=index, max_col=index):
                cell.number_format = column["format"]
    for row_cells in sheet.iter_rows(min_row=start):
        for cell in row_cells:
            if cell.number_format == "General" and isinstance(cell.value, datetime.date):
                cell.number_format = "yyyy-mm-dd hh:mm" if isinstance(cell.value, datetime.datetime) else "yyyy-mm-dd"

    for index in range(1, width + 1):
        letter = get_column_letter(index)
        configured = columns[index - 1].get("width") if index <= len(columns) else None
        if configured:
            sheet.column_dimensions[letter].width = configured
        else:
            longest = max((len(str(c.value)) for (c,) in sheet.iter_rows(min_col=index, max_col=index) if c.value is not None and not str(c.value).startswith("=")), default=8)
            sheet.column_dimensions[letter].width = min(max(longest + 2, 8), 60)

    if columns:
        sheet.freeze_panes = "A2"
        if last >= start:
            sheet.auto_filter.ref = f"A1:{get_column_letter(width)}{last}"

    chart_spec = spec.get("chart")
    if chart_spec and columns and last >= start:
        names = [c.get("header") for c in columns]
        kind = chart_spec.get("type", "bar")
        chart = {"line": LineChart, "pie": PieChart}.get(kind, BarChart)()
        if isinstance(chart, BarChart):
            chart.type = "bar" if kind == "bar" else "col"
        chart.title = chart_spec.get("title")
        for name in chart_spec.get("values", []):
            if name in names:
                index = names.index(name) + 1
                chart.add_data(Reference(sheet, min_col=index, min_row=1, max_row=last), titles_from_data=True)
        if chart_spec.get("categories") in names:
            index = names.index(chart_spec["categories"]) + 1
            chart.set_categories(Reference(sheet, min_col=index, min_row=start, max_row=last))
        chart.width, chart.height = 18, 9
        sheet.add_chart(chart, f"{get_column_letter(width + 2)}2")


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("input")
    parser.add_argument("output")
    args = parser.parse_args()
    if not args.output.lower().endswith(".xlsx"):
        parser.error("the output must end with .xlsx")
    if args.input.lower().endswith(".csv"):
        with open(args.input, newline="", encoding="utf-8-sig") as handle:
            table = list(csv.reader(handle))
        spec = {"sheets": [{"name": "Data", "columns": table[0] if table else [], "rows": [[number(v) for v in r] for r in table[1:]]}]}
    else:
        with open(args.input, encoding="utf-8") as handle:
            spec = json.load(handle)
    sheets = spec.get("sheets") or [spec]
    workbook = Workbook()
    for index, sheet in enumerate(sheets):
        add_sheet(workbook, sheet, index == 0)
    workbook.save(args.output)
    print(f"Wrote {args.output} ({len(sheets)} sheet{'s' if len(sheets) != 1 else ''})")


if __name__ == "__main__":
    main()
