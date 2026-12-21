# 12 — Skills

## 1. Goal & scope

Let users give agents reusable know-how as **skills** in the open Agent Skills format (D11): a folder with `SKILL.md` and optional scripts and resources. Agents see a short index and load a skill when they need it (progressive disclosure).

**In scope:** the skill library (upload, create in the UI, agent-authored, built-in), parsing and validation, storage, attaching skills to agents, the skills index in the prompt, the `load_skill` tool, syncing skill files into sandboxes, endpoints and UI.

**Out of scope:** running skill scripts as special tools — scripts run through the normal `shell` tool in the sandbox.

## 2. Depends on

- 02 (`Skill`, `FileObject`), 05 (`SkillIds`), 06 (tool registry, context builder), 09 (sandbox file sync).

## 3. Concepts

A skill folder:

```
pdf-report/
  SKILL.md            # required
  scripts/build.py    # optional, run in the sandbox
  references/style.md # optional, loaded on demand
  assets/logo.png     # optional
```

`SKILL.md` starts with YAML frontmatter:

```markdown
---
name: pdf-report
description: Create a styled PDF report from markdown. Use when the user asks for a PDF report.
allowed-tools: [shell, write_file]     # optional, informational in v1
---
# PDF report
1. Write the report as markdown in workspace/report.md
2. Run `python ~/.otomo/skills/pdf-report/scripts/build.py workspace/report.md`
...
```

Rules: `name` matches `^[a-z0-9][a-z0-9-]{0,63}$` and the folder name; `description` 1–1024 characters, written so the model knows **when** to use the skill.

## 4. Data model

`Skill` from spec 02. The folder is stored as a zip (`PackageFileId`); `Manifest` lists files with hashes; `SkillMd` caches the markdown body.

## 5. Contracts

```csharp
public interface ISkillService
{
    Task<Skill> ImportAsync(Stream zipOrFolderArchive, SkillSource source, CancellationToken ct); // validate, store; same name → new version
    Task<Skill> CreateAsync(string name, string description, string body, CancellationToken ct);  // authored in the UI
    Task<Skill> UpdateFileAsync(Guid skillId, string path, Stream content, CancellationToken ct);
    Task<Stream> ExportAsync(Guid skillId, CancellationToken ct);                                // zip
    Task<SkillValidation> ValidateAsync(Stream archive, CancellationToken ct);
}
```

### 5.1 `load_skill` tool
`{ name }` → returns `SKILL.md` (frontmatter + body) and a file listing with sandbox paths. If the agent has no sandbox, the result says that scripts cannot run and lists reference files inline (text files ≤ 50 KB total). A second argument `file` (`{ name, file: "references/style.md" }`) returns one resource file's text.

### 5.2 Skills index (context builder section)

```
## Skills
You have these skills. Before doing a task that matches one, call load_skill with its name.
- pdf-report: Create a styled PDF report from markdown. Use when the user asks for a PDF report.
- ...
```

### 5.3 Endpoints

| Method & path | Notes |
|---|---|
| `GET /api/skills` | list: `id, name, description, source, version, enabled, fileCount, hasScripts, usedByAgents` (`hasScripts`: the skill ships files under `scripts/`, so an agent using it needs a sandbox, spec 05 §4.1) |
| `POST /api/skills/import` | multipart zip (or a `.skill` file); `409 already_exists` unless `?replace=true` |
| `POST /api/skills` | `{ name, description, body }` |
| `GET /api/skills/{id}` | detail with manifest and `SKILL.md` |
| `GET /api/skills/{id}/files/{**path}` · `PUT` same | read/write a file (text editor in UI) |
| `DELETE /api/skills/{id}/files/{**path}` | |
| `PUT /api/skills/{id}/enabled` | |
| `GET /api/skills/{id}/export` | zip |
| `DELETE /api/skills/{id}` | 409 if used by a current agent version |
| `POST /api/skills/preview` | multipart like import; validates without storing and returns name, description, full `SKILL.md`, files and the existing skill of that name (import dialog, §8) |
| `PATCH /api/skills/{id}` | `{ description }`: rewrites the frontmatter description (the name is the skill's identity) |
| `POST /api/skills/{id}/duplicate` | `{ name }`: a copy with `Source = Authored` ("Duplicate to edit" for built-ins) |

Implementation notes (SK-02): the ETag of a skill is its `Version`; file `PUT`/`DELETE` and `PATCH` need `If-Match`. Built-in skills answer `409 skill_read_only` to edits, replace and delete. `ImportAsync` takes `replace` (the endpoint's `?replace=true`); importing identical content keeps the version. `Skill.SkillMd` caches the whole `SKILL.md`, frontmatter included. Agent packages (spec 05 §5.2) carry all files of non-built-in skills; on import an embedded skill that does not exist yet is validated like an upload and stored with `Source = Uploaded`.

## 6. Behavior

- **Validation** on import: zip ≤ 50 MB, ≤ 500 files, no path traversal, no symlinks, `SKILL.md` present at the root (or inside a single top-level folder), frontmatter valid. Executable bits on `scripts/*` are preserved.
- **Versioning**: replacing a skill increments `Version` and `ContentHash`. Agents reference skills by ID and always use the latest version.
- **Sandbox sync**: when a sandbox starts (spec 09 §6.3 step 7) and before each run, `SkillSyncService` compares the agent's skills (`ContentHash`) with `~/.otomo/skills/.manifest.json` in the sandbox and uploads changed skills as tar archives to `~/.otomo/skills/<name>/`; removes skills no longer attached. External CLI agents additionally get a copy in the CLI's skills folder (spec 08).
  - Implementation notes (SK-04): "before each run" is done lazily: `SkillSync` runs whenever a tool of the run gets the sandbox (`IToolHost.GetSandboxAsync`, next to the attachment copy), so a run that never touches the sandbox does not start it; when nothing changed it costs one manifest read. The sandbox manager also syncs on every provisioning, before the startup script; a failure there is logged and retried on the next tool use. A changed skill's folder is deleted and uploaded whole, so removed files disappear. The manifest is inside the sandbox and therefore untrusted: entries that are not valid skill names are ignored (no delete can leave `~/.otomo/skills/`), and an unreadable manifest just makes the next sync upload everything. Disabled skills are left out of the index, `load_skill` and the sync.
- **Agent-authored skills**: with workspace control enabled (spec 17), an agent can call `create_skill { name, description, body, files? }`, which always requires approval and creates a skill with `Source = AgentAuthored`.
- **Built-in skills** live in `sandbox/skills/<name>/` in the repo, are embedded into the server at build time, and seeded with `Source = BuiltIn` (read-only; "Duplicate to edit"). v1 set: `docx`, `xlsx`, `pptx`, `pdf` (produce office files with the Python libraries in the base image), `vega-lite-chart`, `web-app` (scaffold a static web app for code artifacts). These back the output types in spec 14.
  - Implementation notes (SK-05): the scripts need only the base image (python-docx, openpyxl, python-pptx, reportlab and matplotlib are installed there), so the Docker test runs them in `otomo-sandbox-base:dev` without network; the full image adds browsers and LibreOffice for previews (spec 14), not for these skills. `vega-lite-chart` is guidance plus `check_spec.py`, which checks a spec (schema, mark, inline data, encoding fields) and can write a standalone HTML page that loads Vega from a CDN; no Vega packages are installed, and otomo renders the spec itself (spec 14 Chart). `web-app` scaffolds and checks a static app (no build step). Built-in content is served from the server assembly (`PackageFileId` is empty), keyed by name and content hash; a server update with changed content bumps `Version` on the next start. IDs are `WellKnownIds.BuiltInSkills`. A user skill that already has a built-in's name keeps it and that built-in is skipped.

## 7. UI

- **Skills** page: library list with search, source badge, used-by count; "Import", "New skill".
- **Skill detail**: file tree + editor (CodeMirror) for text files, rendered `SKILL.md` preview, frontmatter form (name, description), validation messages, export, delete.
- Agent editor → Skills section (spec 05): multi-select with descriptions.
- Implementation notes (SK-06): routes `/skills` and `/skills/<id>`. The file editor is a monospace textarea like the sandbox template editor's (no CodeMirror dependency yet; open item). The name is shown but not editable (it is the skill's identity; "Duplicate" makes a renamed copy). Editing the description rewrites only the `description` line of the frontmatter (quotes, comments and other keys stay); "Duplicate" rewrites only the `name` line. Saving needs `If-Match`; a 412 asks to reload. The import dialog shows the full `SKILL.md`, the file list (`*` marks executables) and a trust warning before anything is stored, and replacing an existing skill needs an explicit checkbox. The agent editor section lists disabled skills too (marked; they are left out of runs).

## 8. Configuration & security

- Skills are code. Imported skills run only inside sandboxes, never on the host.
- Skill text is part of the prompt; a malicious skill can steer the agent. The import dialog shows the full `SKILL.md` before confirming, and the source badge stays visible.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| SK-01 ✅ | Frontmatter parser + validator + archive import/export | Accepts Agent Skills examples; rejects traversal, symlinks, bad names |
| SK-02 ✅ | `ISkillService` + endpoints §5.3 | Integration tests incl. replace/versioning |
| SK-03 ✅ | Skills index section in the context builder + `load_skill` tool (with and without sandbox) | Context golden test; tool returns body and listing |
| SK-04 ✅ | `SkillSyncService` into sandboxes (hash manifest, add/update/remove) | Test with fake sandbox: only changed skills are uploaded |
| SK-05 ✅ | Built-in skills `docx`, `xlsx`, `pptx`, `pdf`, `vega-lite-chart`, `web-app` with working scripts | Each script produces a valid file in the `full` image (Docker test; runs on the base image, see §6 notes) |
| SK-06 ✅ | UI: library, detail editor, import dialog with preview | Playwright: import a fixture skill, edit description, attach to an agent |

## 10. Tests

- Fixture skills in `tests/fixtures/skills/` (valid, invalid frontmatter, traversal zip).
- Built-in skill scripts are tested in the Docker test category.

## 11. Open questions / later

- Skill marketplace / importing from a git URL.
- Enforcing `allowed-tools` from frontmatter while a skill is active.
