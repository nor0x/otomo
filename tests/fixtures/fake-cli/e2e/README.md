# Transcripts for the end-to-end tests

The e2e server (`scripts/e2e-server.sh`) sets `Otomo:Testing:FakeCliDir` to this folder: Claude Code and Codex are then
emulated in the fake sandbox (`src/Otomo.Sandbox/Fake/FakeCliEmulator.cs`), and a run replays `claude.jsonl` or
`codex.jsonl` (built-in hello transcripts when a file is missing). Hand-written like the fixtures in
`tests/fixtures/claude-code/`; no vendor account or CLI was used. `claude.jsonl` has an unknown event with HTML in it, to
check that CLI output is shown as text.
