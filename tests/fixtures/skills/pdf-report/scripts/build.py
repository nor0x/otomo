#!/usr/bin/env python3
"""Fixture script: prints what it would build."""
import sys

print(f"would build {sys.argv[2] if len(sys.argv) > 2 else 'report.pdf'} from {sys.argv[1] if len(sys.argv) > 1 else 'report.md'}")
