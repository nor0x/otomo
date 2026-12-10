# 14 — Output types & artifacts

## 1. Goal & scope

Let the user define **what an agent must produce** (markdown, a code project from a template, a chart, a PDF, Word, Excel, PowerPoint, structured JSON, or a custom format), make the agent reliably produce it, store the results as versioned **artifacts**, and show them in the UI.

**In scope:** `OutputType` definitions (built-in and custom), the prompt contract, delivery modes, validation and retry, templates, the `publish_artifact` tool, artifact storage and versions, preview generation, artifact endpoints, renderers in the UI, the artifact panel and gallery.

**Out of scope:** how office files are generated (built-in skills in spec 12 do it in the sandbox).

## 2. Depends on

- 02 (`OutputType`, `Artifact`, `ArtifactVersion`, `FileObject`), 05 (`OutputTypeId`), 06 (`finish` phase hook, tools), 09 (sandbox file download, office conversion), 12 (built-in skills).

## 3. Concepts

- **Output type** = contract (what to tell the model) + delivery (how the result is handed over) + validation (how otomo checks it) + renderer (how the UI shows it) + optional template and skill.
- **Artifact** = a produced deliverable with versions. Publishing again with the same `artifactId` creates a new version.

## 4. Data model

`OutputType`, `Artifact`, `ArtifactVersion` from spec 02, with:

```csharp
public enum OutputKind { Markdown, Code, Chart, Html, Pdf, Docx, Xlsx, Pptx, Json, Custom }
public enum OutputDelivery { Message, Artifact }

public sealed record OutputValidation
{
    public OutputDelivery Delivery { get; init; } = OutputDelivery.Artifact;
    public bool AutoPublishMessage { get; init; } = true;   // Message delivery: publish the extracted output as an artifact
    public bool ValidateJsonSchema { get; init; } = false;  // Json, Chart
    public string[] AllowedMimeTypes { get; init; } = [];   // Artifact delivery: at least one file must match
    public int MaxRetries { get; init; } = 2;               // feedback loops in RunTask.finish
}
```

### 4.1 Built-in output types (seeded, read-only, `WellKnownIds`)

| Name | Kind | Delivery | Needs | Contract summary |
|---|---|---|---|---|
| Markdown document | Markdown | Message | — | "Your final answer is the document, in GitHub-flavored markdown." |
| Structured JSON | Json | Message | — | "End with exactly one ```json block that validates against this schema: …" (schema set when copied) |
| Chart | Chart | Message | — | "Produce a Vega-Lite v5 spec in one ```vega-lite block; inline the data values." |
| HTML page | Html | Artifact | sandbox | "Write a single self-contained `index.html` and publish it." |
| Code project | Code | Artifact | sandbox | "Build the project in `workspace/<name>`; publish the folder; include a README." Optional template. |
| PDF report | Pdf | Artifact | sandbox (`pdf` skill) | "Use the pdf skill; publish the PDF." |
| Word document | Docx | Artifact | sandbox (`docx` skill) | "Use the docx skill; publish the .docx." |
| Excel workbook | Xlsx | Artifact | sandbox (`xlsx` skill) | "Use the xlsx skill; publish the .xlsx." |
| PowerPoint deck | Pptx | Artifact | sandbox (`pptx` skill) | "Use the pptx skill; publish the .pptx." |

Users copy a built-in to customize it (e.g. "Weekly status report" = Docx + company template + specific contract), or create `Custom` types with any contract, schema, skill and template.

## 5. Contracts

### 5.1 `publish_artifact` tool

```json
{
  "title": "Q3 market report",
  "kind": "docx",
  "paths": ["workspace/report.docx"],      // sandbox files or folders (Code: a folder)
  "content": null,                         // alternative to paths: inline text (markdown/json/vega-lite/html)
  "entryPath": "report.docx",              // main file inside the artifact; default: first file / index.html
  "artifactId": null,                      // set to publish a new version of an existing artifact
  "description": "optional notes"
}
```

Behavior: idempotent per tool call (memoized by `toolCallId`); downloads `paths` as a tar from the sandbox (spec 09), stores each file as a `FileObject` (origin `Artifact`), creates `Artifact` + `ArtifactVersion` (or a new version), appends an `artifact.published` entry, emits `artifact.published`, starts the preview task if needed. Limits: 200 MB and 2,000 files per version; `.git`, `node_modules`, `.venv`, `__pycache__` are excluded from folders. Returns `{ artifactId, versionNumber, url }`. Also exposed through the otomo MCP server (spec 13) for external CLI agents and the `otomo publish` helper (spec 09).

### 5.2 Validator

```csharp
public interface IOutputValidator
{
    /// Called by RunTask.finish (spec 06 §6.1). Returns ok, or feedback for the model.
    Task<OutputValidationResult> ValidateAsync(OutputValidationContext ctx, CancellationToken ct);
}
public sealed record OutputValidationResult(bool Ok, string? Feedback, ExtractedOutput? Output);
```

Rules:
- **Message delivery**: extract from the final assistant message — Markdown: the whole text; Json: the last ```json block (or the whole message if it parses); Chart: the last ```vega-lite (or ```json with `$schema` containing `vega-lite`) block. Validate JSON syntax; with `ValidateJsonSchema`, validate against `OutputType.JsonSchema` (Chart uses the bundled Vega-Lite v5 schema). On success with `AutoPublishMessage`, publish an artifact automatically (`publish_artifact` semantics with `content`).
- **Artifact delivery**: at least one artifact published during the run with `kind` equal to the output kind and, if set, a file matching `AllowedMimeTypes`. Office files are checked to open (zip structure with the expected main part); PDFs start with `%PDF`.
- Failure feedback example: "Your output must include a published .docx artifact. Use the docx skill, then call publish_artifact with kind 'docx'."

### 5.3 Templates
`OutputType.TemplateFileId` points to a zip. Before each run of an agent whose output type has a template, the template is synced to `~/.otomo/templates/<output-type-slug>/` in the sandbox (same mechanism as skills, spec 12). The contract text may reference `{{template.path}}`. Typical: a Svelte/React starter for Code, a reference `.docx` for Word (the `docx` skill accepts a reference document for styles), a `.pptx` master for decks.

### 5.4 Preview task (`otomo.artifact.preview`)
For Docx/Xlsx/Pptx versions: if the agent's sandbox has the `office-convert` capability, copy the file into `~/.otomo/preview/`, run `soffice --headless --convert-to pdf`, store the PDF as `PreviewFileId`. Failures are logged; the UI then offers download only. Runs asynchronously; does not block the run.

### 5.5 Endpoints

| Method & path | Notes |
|---|---|
| `GET/POST /api/output-types`, `GET/PUT/DELETE /api/output-types/{id}`, `POST /api/output-types/{id}/copy` | built-ins read-only; delete → 409 if used |
| `POST /api/output-types/{id}/template` | upload template zip |
| `GET /api/artifacts` | `?agentId=&threadId=&kind=&pinned=&q=&cursor=` |
| `GET /api/artifacts/{id}` | with current version and version list |
| `PATCH /api/artifacts/{id}` | `{ title?, pinned? }` |
| `POST /api/artifacts/{id}/archive`, `DELETE /api/artifacts/{id}` | |
| `GET /api/artifacts/{id}/versions/{n}` | version detail |
| `GET /api/artifacts/{id}/versions/{n}/files/{**path}` | serves a file; for `text/html` and SVG adds `Content-Security-Policy: sandbox allow-scripts` and `X-Content-Type-Options: nosniff` |
| `GET /api/artifacts/{id}/versions/{n}/download` | single file, or zip for multi-file versions |
| `GET /api/artifacts/{id}/versions/{n}/preview` | the PDF preview if any |
| `POST /api/artifacts/{id}/versions/{n}/to-knowledge` | `{ knowledgeBaseId }` → knowledge document (spec 11, `SourceKind = Artifact`) |

## 6. Behavior

- The context builder (spec 06 §5.5) adds the output contract section: kind, delivery, contract text (with `{{template.path}}` rendered), and for Artifact delivery the instruction to call `publish_artifact`.
- Jobs can override the agent's output type (spec 16).
- An agent without an output type can still publish artifacts; no validation runs.
- Deleting an artifact deletes its versions and `FileObject`s (blobs are collected by the blob GC).

## 7. UI

- **Artifact panel** (chat side panel): artifacts of the current thread, newest first; opening one shows the renderer, a version switcher, download, pin, "Add to knowledge base", "Open in new tab".
- **Renderers** (`web/src/lib/artifacts/renderers/`): Markdown (same renderer as chat), Code (file tree + Shiki highlighting + "Download zip" + "Run preview" when the agent's sandbox has a running port), Chart (`vega-embed`), Html (sandboxed iframe from the files endpoint), Pdf (`pdf.js`), Docx/Xlsx/Pptx (PDF preview + download), Json (collapsible tree), Custom (by MIME type: image, text, else download).
- **Artifacts page**: gallery/grid across agents with filters (agent, kind, pinned), search by title.
- **Settings → Output types**: list, editor (kind, delivery, contract editor with preview of the final prompt section, JSON schema editor with validation, template upload, skill picker, allowed MIME types, retries).
- Chat: `artifact.published` entries render as artifact cards that open the panel.

## 8. Configuration & security

- HTML/SVG artifacts are untrusted active content: always served with the CSP sandbox header (opaque origin) and rendered in `<iframe sandbox="allow-scripts">` without `allow-same-origin`.
- `Otomo:Artifacts:MaxVersionMb` (default 200).

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| OT-01 | `OutputType` CRUD + copy + template upload; seed built-ins | Built-ins present after first start; read-only enforced |
| OT-02 | Contract section in the context builder incl. template path | Context golden tests per kind |
| OT-03 | `publish_artifact` tool (paths and content variants, versions, exclusions, limits, idempotency) | Tool tests with fake sandbox; same tool call rerun creates no duplicate |
| OT-04 | `IOutputValidator` for Message and Artifact delivery incl. JSON schema and Vega-Lite schema | Unit tests per kind; feedback strings stable |
| OT-05 | Hook validator into `RunTask.finish` with retries and auto-publish | Test: first answer lacks the json block → feedback → second answer passes |
| OT-06 | Template sync to sandboxes | Template appears at `~/.otomo/templates/<slug>/` before a run |
| OT-07 | Preview task with LibreOffice conversion | Docker test: docx → PDF preview stored |
| OT-08 | Artifact endpoints incl. CSP headers and to-knowledge | Integration tests; HTML file response has CSP sandbox |
| OT-09 | Renderers + artifact panel + gallery | Playwright with fixture artifacts of every kind |
| OT-10 | Output type editor UI | Playwright: create a custom Json type with a schema, attach to an agent |

## 10. Tests

- Fixture artifacts for each kind in `tests/fixtures/artifacts/`.
- End-to-end (Docker category): an agent with the Word output type and a scripted `FakeChatClient` that calls the docx skill script and publishes → artifact with PDF preview.

## 11. Open questions / later

- In-UI editing of artifacts (user edits create new versions).
- Sharing artifacts via public links.
- Exporting a code artifact to a git repository.
