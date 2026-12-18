#!/usr/bin/env python3
"""Print a PDF's page count, metadata and the text of its first pages.

Uses pypdf when it is installed, else a small built-in reader that handles uncompressed and Flate-compressed text.
Usage: pdf_info.py FILE.pdf [--pages N]
"""
import argparse
import re
import zlib


def fallback(data, pages):
    count = len(re.findall(rb"/Type\s*/Page(?!s)", data))
    title = re.search(rb"/Title\s*\((.*?)\)", data)
    texts = []
    for match in re.finditer(rb"stream\r?\n(.*?)\r?\nendstream", data, re.S):
        raw = match.group(1)
        try:
            raw = zlib.decompress(raw)
        except zlib.error:
            pass
        parts = re.findall(rb"\((.*?)(?<!\\)\)\s*Tj|\[(.*?)\]\s*TJ", raw, re.S)
        line = []
        for tj, array in parts:
            if tj:
                line.append(tj)
            else:
                line.extend(re.findall(rb"\((.*?)(?<!\\)\)", array))
        if line:
            texts.append(b" ".join(line).decode("latin-1", "replace"))
        if len(texts) >= pages:
            break
    return count, title.group(1).decode("latin-1", "replace") if title else None, texts


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("file")
    parser.add_argument("--pages", type=int, default=3)
    args = parser.parse_args()
    with open(args.file, "rb") as handle:
        data = handle.read()
    if not data.startswith(b"%PDF-"):
        raise SystemExit(f"{args.file} is not a PDF")
    try:
        import pypdf  # noqa: PLC0415 (optional)
        reader = pypdf.PdfReader(args.file)
        count = len(reader.pages)
        title = reader.metadata.title if reader.metadata else None
        texts = [page.extract_text() or "" for page in reader.pages[: args.pages]]
    except ImportError:
        count, title, texts = fallback(data, args.pages)
    print(f"pages: {count}")
    print(f"title: {title or '-'}")
    for number, text in enumerate(texts, 1):
        print(f"\n--- text {number} ---\n{text.strip()}")


if __name__ == "__main__":
    main()
