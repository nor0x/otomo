Built-in skills (specs 12, 14).

Each folder is one skill in the Agent Skills format (`SKILL.md` with `name` and `description`, plus `scripts/` where the skill runs code; `home-design` has none). The
server embeds these folders at build time and seeds them as read-only skills (`Source = BuiltIn`); files under
`scripts/` are executable in the sandbox. Scripts may only use what the base sandbox image installs.

Test: `dotnet test tests/Otomo.Sandbox.Tests --filter BuiltinSkillTests` runs `tests/fixtures/skills/builtin-smoke.sh`
in `otomo-sandbox-base:dev` and checks every output file.
