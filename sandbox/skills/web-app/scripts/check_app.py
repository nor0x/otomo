#!/usr/bin/env python3
"""Check a static web app folder: index.html parses, local references exist, external URLs are listed.

Usage: check_app.py FOLDER
Exit code 1 when there are problems.
"""
import argparse
import os
import re
import sys
from html.parser import HTMLParser
from urllib.parse import unquote, urlparse

REFERENCE_ATTRIBUTES = {("script", "src"), ("link", "href"), ("img", "src"), ("source", "src"), ("video", "src"), ("audio", "src"), ("iframe", "src")}


class References(HTMLParser):
    def __init__(self):
        super().__init__()
        self.references = []
        self.anchors = []

    def handle_starttag(self, tag, attrs):
        for name, value in attrs:
            if value and (tag, name) in REFERENCE_ATTRIBUTES:
                self.references.append((tag, value))
            elif value and tag == "a" and name == "href":
                self.anchors.append(value)


def check(folder):
    problems, external = [], []
    index = os.path.join(folder, "index.html")
    if not os.path.isfile(index):
        return [f"{folder} has no index.html"], external
    pages = [os.path.join(root, name) for root, _, names in os.walk(folder) for name in names if name.endswith(".html")]
    for page in pages:
        parser = References()
        with open(page, encoding="utf-8", errors="replace") as handle:
            text = handle.read()
        parser.feed(text)
        relative_page = os.path.relpath(page, folder)
        if "<title>" not in text.lower():
            problems.append(f"{relative_page}: no <title>")
        for tag, value in parser.references + [("a", a) for a in parser.anchors]:
            url = urlparse(value)
            if url.scheme in ("http", "https") or value.startswith("//"):
                external.append(f"{relative_page}: {value}")
            elif url.scheme == "file":
                problems.append(f"{relative_page}: file:// reference {value}; use a relative path")
            elif not url.scheme and url.path:
                path = unquote(url.path)
                target = os.path.join(folder, path.lstrip("/")) if path.startswith("/") else os.path.join(os.path.dirname(page), path)
                target = os.path.normpath(target)
                if os.path.isdir(target):
                    target = os.path.join(target, "index.html")
                if not os.path.exists(target):
                    problems.append(f"{relative_page}: <{tag}> points to {value}, which does not exist")
    for root, _, names in os.walk(folder):
        for name in names:
            if name.endswith((".js", ".css")):
                with open(os.path.join(root, name), encoding="utf-8", errors="replace") as handle:
                    for match in re.finditer(r"https?://[^\s'\")]+", handle.read()):
                        external.append(f"{os.path.relpath(os.path.join(root, name), folder)}: {match.group(0)}")
    return problems, external


def main():
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("folder")
    args = parser.parse_args()
    problems, external = check(args.folder)
    for problem in problems:
        print(f"- {problem}")
    if external:
        print("External URLs (need network access):")
        for url in sorted(set(external)):
            print(f"  {url}")
    if problems:
        sys.exit(1)
    print("The app looks fine.")


if __name__ == "__main__":
    main()
