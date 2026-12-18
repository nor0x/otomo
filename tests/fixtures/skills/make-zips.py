#!/usr/bin/env python3
"""Writes the skill archives next to this script (spec 12 §10): two hostile ones and a valid pdf-report.zip."""
import pathlib
import zipfile

here = pathlib.Path(__file__).parent
skill_md = b"---\nname: evil\ndescription: A hostile archive.\n---\n# Evil\n"

with zipfile.ZipFile(here / "traversal.zip", "w") as z:
    z.writestr("evil/SKILL.md", skill_md)
    z.writestr("evil/../../evil.sh", b"#!/bin/sh\necho owned\n")

with zipfile.ZipFile(here / "symlink.zip", "w") as z:
    z.writestr("evil/SKILL.md", skill_md)
    link = zipfile.ZipInfo("evil/passwd")
    link.create_system = 3
    link.external_attr = (0o120777 << 16)
    z.writestr(link, b"/etc/passwd")

# A valid archive of the pdf-report folder (the web e2e test imports it), with the unix modes kept.
with zipfile.ZipFile(here / "pdf-report.zip", "w", zipfile.ZIP_DEFLATED) as z:
    for path in sorted((here / "pdf-report").rglob("*")):
        if path.is_file():
            info = zipfile.ZipInfo(str(path.relative_to(here)), (2026, 1, 1, 0, 0, 0))
            info.create_system = 3
            info.external_attr = (0o100755 if path.parent.name == "scripts" else 0o100644) << 16
            info.compress_type = zipfile.ZIP_DEFLATED
            z.writestr(info, path.read_bytes())
