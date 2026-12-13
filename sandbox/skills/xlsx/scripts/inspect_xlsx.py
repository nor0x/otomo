#!/usr/bin/env python3
"""Print the sheets of an Excel workbook: size and first rows (formulas as written).

Usage: inspect_xlsx.py FILE.xlsx [--rows N]
"""
import argparse

from openpyxl import load_workbook


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("file")
    parser.add_argument("--rows", type=int, default=10)
    args = parser.parse_args()
    workbook = load_workbook(args.file, read_only=True)
    for sheet in workbook.worksheets:
        print(f"## {sheet.title} ({sheet.max_row} rows x {sheet.max_column} columns)")
        for row in sheet.iter_rows(max_row=args.rows, values_only=True):
            print(" | ".join("" if v is None else str(v) for v in row))
        print()


if __name__ == "__main__":
    main()
