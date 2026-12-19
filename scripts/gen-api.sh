#!/usr/bin/env bash
# Regenerates web/src/lib/api/openapi.json (written by the server build) and the TypeScript types, and the
# OpenUI library spec and prompt section.
set -euo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
dotnet build src/Otomo.Server.Host --nologo -v quiet
npm --prefix web run gen:api
# The OpenUI library spec and prompt section (spec 27 §5.2)
npm --prefix web run gen:openui
