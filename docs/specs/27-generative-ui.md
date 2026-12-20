# 27 — Generative UI with OpenUI

## 1. Goal & scope

Agents answer in markdown, and when they want something interactive they publish an HTML artifact that runs in a sandboxed frame (spec 14). Neither is a good fit for the many small, structured UIs an answer often wants: a comparison table with a chart, a form to fill in before the agent goes on, three options as buttons, a small dashboard of a job's results that stays current. This spec lets agents **generate UI**: they write a short program in **OpenUI Lang** ([thesysdev/openui](https://github.com/thesysdev/openui), MIT), and the SPA renders it with otomo's own components, in the page, while it streams.

- **In threads.** An assistant message can contain `openui` blocks between its markdown. They render as cards, tables, charts and forms that look like the rest of the app, and their buttons and forms talk back to the agent.
- **In questions.** `ask_user` can carry a UI instead of plain options, so a question can be a real form; submitting it answers the question.
- **As artifacts.** A new output kind `openui` stores a program (with optional data files) as a versioned artifact that renders in the artifact panel, the gallery and the home page's artifact widget, and can read live workspace data.

**In scope:** the otomo component library and its versioning, the generated system-prompt section, the `openui` fences in messages, rendering with `@openuidev/svelte-lang`, actions and how they reach the agent, read-only queries, state, the C# parser and validator with the conformance fixtures, the `openui` output kind and built-in output type, `ask_user` with a UI, saving an inline UI as an artifact, limits and the security model.

**Out of scope:**
- OpenUI's React packages (`@openuidev/react-ui`, `react-headless`, `browser-bundle`), its chat shell (`AgentInterface`), its cloud gateway, server packages and channel adapters. otomo has its own chat and transport.
- **Mutations** (`Mutation(...)`): UIs that change data or run tools. v1 UIs read, they never act (D77); §11.
- OpenUI's **edit mode** (the model sends only changed statements, merged by the host) and in-UI editing of a program by the user (§11).
- Generative UI in places other than threads, questions and artifacts (home designs keep their own formats, spec 26).

## 2. Depends on

- 05 (`AgentConfig`, agent editor), 06 (context builder, `RunTask.finish`, `ask_user` as a sleeping tool), 08 (instructions file of external CLI agents), 14 (output types, validator, `publish_artifact`, artifact renderers and endpoints), 15 (question cards, the answer endpoint, the inbox), 19 (markdown renderer, `components/ui`, `t()`, CSP), 20 (the `artifact` widget), 23 (guest messages render like host messages), 26 (home data scopes §5.3, `navigate` route names and the external-link dialog §6.6, app-wide themes).
- Decisions: D9 (Svelte), D16 (untrusted content), D38 (bundled SPA's CSP), D70 (nothing on the home page acts for the user), and the new D75–D77.

## 3. Concepts

All terms are in the glossary under "Generative UI (spec 27)".

- **OpenUI Lang**: a line-oriented language for UI. One statement per line, `name = expression`; the program starts at the statement `root`; components are called with positional arguments in the order of their schema; references may point forward, so a program is useful while it streams. Example:

  ```
  root = Card([title, chart, actions], "Revenue")
  title = Text("Revenue grew **38%** in the first half.")
  chart = BarChart(["Jan", "Feb", "Mar", "Apr", "May", "Jun"], [Series("Revenue", [12, 15, 14, 18, 21, 25])])
  actions = Buttons([Button("Break down by region", @ToAssistant("Break the revenue down by region"))])
  ```

  `$name` is a state variable the UI writes; `@Name(…)` is a built-in or custom function or action. The language has no statements that run code. otomo implements **OpenUI Lang 1.x** as specified in the repository's `spec/language.md` and `spec/prompt.md` and checks itself against `spec/fixtures/1.0` (D76).
- **UI program** (short: program): the OpenUI Lang text of one UI. It lives in an **`openui` block** of an assistant message (a fenced block with the info string `openui`), in the `ui` of a question, or in the entry file of an `openui` artifact.
- **Component library** (`otomo` library): the set of components, functions, actions and query tools a program may use, with Zod schemas and descriptions. Each component is a Svelte component built on `components/ui` and the app's tokens. The library has a version; it only grows in compatible ways, so stored programs keep rendering (§4.3).
- **UI section**: the system-prompt section generated from the library that teaches the model the syntax, the components and the rules (§5.2). It is generated at build time, checked in, and served to the context builder as an embedded resource.
- **UI action**: what a click or form submit in a program asks for (§6.3). Local ones (`@Set`, `@Reset`, `@Run` of a query) change the UI; `@ToAssistant` becomes a user message marked as a UI action; navigation, copy and links go through the host like home-design intents.
- **Query**: a read-only data source a program can bind to (`Query("home.agents", {}, {agents: []})`). v1 has two families: home data scopes and the artifact's own data files (§5.6). There are no mutations.

## 4. Data model

### 4.1 Changes to existing types

| Type | Change |
|---|---|
| `OutputKind` (spec 14 §4) | New value `OpenUi` (JSON `openui`). |
| `AgentConfig` (spec 05) | New `Ui: UiSettings` (below). Absent in stored versions = defaults. |
| `UserMessagePayload` (spec 02 §4.4) | New optional `UiAction: UiActionPayload?` (below). `Text` is the action's message. |
| `InputRequestPayload`, kind `Question` (spec 15 §4) | New optional `Ui: QuestionUi?` = `{ Program, LibraryVersion }`. |
| `ArtifactVersion.Metadata` (spec 02 §4.5) | For `openui` versions: `{ "openui": { "library": "otomo", "libraryVersion": 1, "langVersion": "1.0" } }`. |

```csharp
public sealed record UiSettings
{
    public bool Inline { get; init; } = false;     // include the UI section; agents may write openui blocks
    public int MaxRepairs { get; init; } = 1;      // 0–3: feedback loops for invalid blocks in the final answer (§6.5)
}

public sealed record UiActionPayload
{
    public required UiSourceRef Source { get; init; }
    public required string Action { get; init; }          // "continue_conversation" (@ToAssistant)
    public required string Label { get; init; }           // the clicked control's label, ≤ 200 characters
    public string? FormName { get; init; }
    public JsonElement? FormState { get; init; }          // ≤ 32 KB serialized
    public JsonElement? Context { get; init; }            // @ToAssistant's second argument, ≤ 32 KB
}

public sealed record UiSourceRef
{
    public required UiSourceKind Kind { get; init; }      // Message, Artifact
    public long? EntrySeq { get; init; }                  // Message: the assistant entry
    public int? BlockIndex { get; init; }                 // Message: 0-based index of the openui block in that entry
    public Guid? ArtifactId { get; init; }                // Artifact
    public int? VersionNumber { get; init; }
}
```

No new tables and no new entry types: an inline UI is part of its assistant message's text, a question's UI is part of its input request, and an `openui` artifact is an artifact. Migrations are needed only if a column changes; the payloads are JSON, so `./scripts/ef.sh check` must stay clean without one.

### 4.2 Program storage

- **Inline**: the assistant message's `Text` holds the fence verbatim. The transcript, compaction, export to markdown and the context builder see exactly what the model wrote.
- **Artifact**: an `openui` version has an entry file `index.oui` (MIME `text/x-openui; charset=utf-8`) and optional data files under `data/` (`.json`, `.csv`, at most 20 files, 5 MB each). `publish_artifact` with `content` creates a version with only `index.oui`; with `paths` it takes a folder that contains `index.oui`.
- **Question**: `InputRequestPayload.Ui.Program`, at most 64 KB.

### 4.3 The `otomo` component library (version 1)

The library is defined once in the SPA (`web/src/lib/openui/library/`): `schema.ts` holds the Zod schemas, descriptions, functions, actions and query tools and imports nothing from Svelte, so the generator (§5.2) can run it in Node; `components.ts` binds each schema to its Svelte component. Root component: `Stack`. Arguments are positional in the order below; `?` marks optional ones; `$` marks a prop that can bind a state variable (`reactive(...)`).

**Layout**

| Component | Arguments | Notes |
|---|---|---|
| `Stack` | `children[]`, `direction? "column"\|"row"`, `gap? "sm"\|"md"\|"lg"` | Root. Rows wrap on narrow screens. |
| `Card` | `children[]`, `title?`, `description?` | |
| `Grid` | `children[]`, `columns? 1–4` | Collapses to one column below 640 px. |
| `Tabs` / `Tab` | `Tabs(tabs: Tab[])`, `Tab(label, children[])` | |
| `Accordion` / `AccordionItem` | `Accordion(items[])`, `AccordionItem(title, children[], open?)` | |
| `Separator` | — | |

**Content**

| Component | Arguments | Notes |
|---|---|---|
| `Heading` | `text`, `level? 1–4` | |
| `Text` | `markdown`, `variant? "body"\|"muted"\|"small"` | Rendered by the chat's `Markdown` component with its sanitizing rules (spec 19 §9.1). |
| `Callout` | `text`, `tone? "info"\|"success"\|"warning"\|"danger"`, `title?` | |
| `Badge` | `text`, `tone?` | |
| `Code` | `code`, `language?` | Shiki, copy button. |
| `Image` | `src`, `alt`, `caption?` | Same sources as markdown images: otomo URLs and `data:` only; in an artifact also `data/…` files of the same version. Others render as a link "Image: alt". |
| `AgentChip` | `slug` | The agent's avatar and name; links to the agent. Unknown slugs render as plain text. |

**Data**

| Component | Arguments | Notes |
|---|---|---|
| `Table` | `columns: Column[]`, `rows: (any[] \| object)[]`, `caption?` | Client-side sorting; 50 rows per page; at most 1,000 rows. |
| `Column` | `key`, `label`, `format? "text"\|"number"\|"currency"\|"percent"\|"date"\|"datetime"`, `align?` | Formats use the user's locale. |
| `List` / `ListItem` | `List(items[], ordered?)`, `ListItem(title, description?, trailing?)` | |
| `Stat` | `label`, `value`, `delta?`, `trend? "up"\|"down"\|"flat"`, `help?` | |
| `Progress` | `value`, `max?`, `label?` | |
| `Steps` / `Step` | `Steps(items[])`, `Step(title, status? "pending"\|"active"\|"done"\|"error", description?)` | |
| `BarChart` | `labels[]`, `series: Series[]`, `stacked?`, `horizontal?` | Charts are Vega-Lite specs built by the component (D21's pinned vega-embed, lazy), never written by the model. |
| `LineChart` | `labels[]`, `series: Series[]`, `area?` | |
| `PieChart` | `labels[]`, `values[]`, `donut?` | |
| `ScatterChart` | `points: {x, y, label?}[]`, `xLabel?`, `yLabel?` | |
| `Series` | `name`, `values[]` | |
| `VegaLite` | `spec` (object) | Escape hatch with the Chart renderer's limits (spec 14 §9.1: `ast: true`, no actions, the same-version loader). |

**Forms**

| Component | Arguments | Notes |
|---|---|---|
| `Form` | `name`, `buttons: Button \| Buttons`, `fields[]` | Groups fields; the buttons' actions carry the form's state. |
| `FormControl` | `label`, `field`, `hint?` | The label of one field. |
| `Input` | `name`, `placeholder?`, `type? "text"\|"email"\|"url"\|"number"\|"date"`, `rules?`, `$value?` | No `password` or `file` type (§8). |
| `TextArea` | `name`, `placeholder?`, `rules?`, `$value?` | |
| `Select` | `name`, `items: SelectItem[]`, `placeholder?`, `rules?`, `$value?` | |
| `SelectItem` | `value`, `label` | Also the items of `RadioGroup`. |
| `RadioGroup` | `name`, `items: SelectItem[]`, `rules?`, `$value?` | |
| `CheckBox` / `Switch` | `name`, `label`, `$value?` | |
| `Slider` | `name`, `min`, `max`, `step?`, `$value?` | |
| `DatePicker` | `name`, `rules?`, `$value?` | |

`rules` (`Rules` in the signatures) is OpenUI's validation object (`required`, `email`, `url`, `numeric`, `minLength`, `maxLength`, `min`, `max`, `pattern`). The form components follow the argument order of OpenUI's own library (`Form(name, buttons, fields)`, `FormControl(label, field)`, `Input(name, placeholder, type, rules, value)`, `Select(name, items, placeholder, rules, value)`), because the prompt section lang-core generates teaches forms with exactly those calls.

**Actions and controls**

| Component | Arguments | Notes |
|---|---|---|
| `Button` | `label`, `action`, `variant? "primary"\|"secondary"\|"ghost"\|"danger"`, `disabled?` | |
| `Buttons` | `children[]` | |
| `FollowUps` | `prompts: string[]` | Chips; each sends its own text with `@ToAssistant` (label = message). |

**Functions**: OpenUI's built-ins (`@Count`, `@First`, `@Last`, `@Sum`, `@Avg`, `@Min`, `@Max`, `@Filter`, `@Sort`, `@Round`, `@Abs`, `@Floor`, `@Ceil`, `@Each`) and `@Format(value, format)` with the `Column` formats.

**Actions**: OpenUI's built-ins `@ToAssistant(message, context?)`, `@OpenUrl(url)`, `@Set($var, value)`, `@Reset($var…)`, `@Run(query)`, and otomo's custom actions `@Navigate(route, id?)`, `@Compose(text)`, `@Copy(text)`, `@Download(path)` (§6.3).

**Query tools**: §5.6.

**Versioning rules (D75).** The library's `LibrarySpec` (`library.toSpec()`) is checked in as `src/Otomo.OpenUi/Library/otomo.spec.json`. Within a library version, a change may only add components, functions, actions, query tools, optional arguments at the end of a component's list, and enum values. Removing or reordering anything, or making an optional argument required, needs a new library version, and the renderer keeps the old version's components for stored programs. A test compares the generated spec with the checked-in one and fails on an incompatible change unless the version was raised (OU-02).

### 4.4 Limits

| Limit | Value | Where enforced |
|---|---|---|
| Program size | 64 KB per block, question or `index.oui` | validator (server), renderer shows an error card past it |
| `openui` blocks per message | 8 | renderer renders the first 8, the rest as code |
| Statements per program | 2,000 | validator, renderer |
| Rendered nodes per program | 5,000 (after `@Each`) | renderer stops and shows "UI too large" |
| Nesting depth | 32 | validator, renderer |
| Table rows | 1,000 | component |
| Query refresh | at least 30 s; queries pause while the page is hidden | renderer |
| Action payloads | `FormState` and `Context` 32 KB each, `Label` 200, message 4,000 characters | SPA and the messages endpoint |

## 5. Contracts

### 5.1 `openui` blocks in messages

- A block is a fenced code block whose info string is `openui` or `openui-lang` (the tag of OpenUI's own inline mode), optionally followed by attributes the renderer ignores. The prompt asks for `openui`. Blocks are found with CommonMark's fence rules, as the SPA's markdown renderer finds them, so the server and the SPA count the same blocks (`OpenUiFences.Extract`); the program inside a block is then prepared as OpenUI Lang 1.x §1.2 says (comments stripped, a stray inner fence handled). Blocks tagged `openui-js`, which that section says are scripts, are **never run**: otomo renders them as plain code (D75).
- A message may mix markdown and blocks. Each block is an independent program with its own state.
- Programs in messages may use every component, function and action, and the `home.*` query tools; the `file` query tool is for artifacts only.

### 5.2 The UI section and the generator

- `npm --prefix web run gen:openui` runs `web/scripts/gen-openui.ts`: it builds the library from `schema.ts` with `@openuidev/lang-core` and writes
  - `src/Otomo.OpenUi/Library/otomo.spec.json` (the `LibrarySpec`),
  - `src/Otomo.Runtime/Prompts/openui.md` (the prompt text of `generateSystemPrompt` with otomo's options: `toolCalls` on with only the query tools of §5.6, `bindings` on, `builtinFunctions` on, no edit mode, a short `preamble` and three `examples`, and `additionalRules` that say there are no mutations, that UI text is shown to the user as is, and that a UI is for structure and interaction while prose stays markdown).
- `./scripts/gen-api.sh` runs it too. `gen:openui -- --check` fails when the checked-in files differ from what it would write; CI runs it.
- Both files are embedded resources. The prompt is at most 6,000 tokens (`o200k_base`; 5,104 with library version 1); a test enforces it.
- lang-core's prompt is written for hosts with mutations and agent-side tools. The generator removes what otomo does not offer (D77): the Mutation section and its example and rule, the "Data Workflow" section (it tells the model to call the query tools itself, which agents cannot), and Mutation in the tool lines, and it replaces "use realistic mock data" with "never invent data". Each edit must match exactly once, so a change upstream fails the generator instead of passing silently.
- **Context builder** (spec 06 §5.5): a section **"Interactive UI"** with `openui.md` follows the output contract when `AgentConfig.Ui.Inline` is on or the output type's kind is `openui`. The section is part of the stable prefix. For external CLI agents (spec 08) the same text is appended to the instructions file.
- **Preamble** (`Prompts/preamble.md`, spec 06 §5.5): one paragraph on `<ui_action>` (§6.4), always present, because a thread can hold UI actions from an earlier agent version.

### 5.3 Parser and validator (`Otomo.OpenUi`)

A new project `src/Otomo.OpenUi` (no dependencies beyond the BCL and `System.Text.Json`) with tests in `tests/Otomo.OpenUi.Tests`:

```csharp
public static class OpenUiParser
{
    /// Batch parse of a complete program against a library spec.
    public static OpenUiParseResult Parse(string program, OpenUiLibrarySpec library);
}
public sealed record OpenUiParseResult(
    string? Root, IReadOnlyList<OpenUiStatement> Statements,
    IReadOnlyList<OpenUiError> Errors, IReadOnlyList<string> Unresolved, IReadOnlyList<string> Orphans);
public sealed record OpenUiError(string Code, string Severity, string? StatementId, string? Component, string? Path, string Message);

public static class OpenUiFences
{
    /// The openui blocks of a markdown text, with their index, as OpenUI Lang 1.x §1.2 extracts them.
    public static IReadOnlyList<OpenUiBlock> Extract(string markdown);
}

public interface IOpenUiValidator
{
    /// Parse + library checks + otomo's limits (§4.4) and rules (§5.6, §8). Never evaluates expressions or runs queries.
    OpenUiValidation Validate(string program, OpenUiContext context);   // context: Message, Question, Artifact
}
```

- Error codes are OpenUI's (`unknown-component`, `missing-required`, `null-required`, `type-mismatch`, `excess-args`, `unknown-function`, `no-root`, `parse-failed`, …) plus otomo's `too-large`, `too-deep`, `mutation-unavailable`, `query-unavailable` (a query tool that does not exist or is not allowed in the context) and `forbidden-input-type`.
- **Conformance** (D76): `tests/fixtures/openui/1.0/` vendors the upstream `spec/fixtures/1.0` folder (with its `README.md`, the upstream commit in `SOURCE.md`, and the MIT notice). The tests run every case of the `grammar`, `entry` and `errors` areas against `Parse` and compare `root`, `errors` (as a multiset of codes), `unresolved`, `orphans` and `incomplete` as the fixtures' README prescribes. `evaluation`, `state`, `actions`, `editing` and `streaming` are the renderer's business and run in the web tests against lang-core (OU-04).
- Feedback for the model (§6.5) names the error code, statement, component and path, never values from the program's strings (spec 14 §9.1, D16).

### 5.4 Artifacts

- **`publish_artifact`** accepts `kind: "openui"` with `content` (the program) or `paths` (a folder with `index.oui` and `data/`). The program is validated with context `Artifact`; errors make the tool fail with the feedback text and nothing is published. `entryPath` is always `index.oui`.
- **Built-in output type "Interactive UI"** (`WellKnownIds.BuiltInOutputTypes["openui"]` = `01900000-0000-7000-8000-000000000310`, kind `OpenUi`, delivery `Message`, `AutoPublishMessage` on): contract "Your final answer contains exactly one `openui` block: the deliverable. Use markdown around it only for short context." The validator extracts the **last** `openui` block of the final answer, validates it, and on success auto-publishes it (a new version of the thread's latest `openui` artifact of this output type, spec 14 §9.1).
- **Endpoints** (spec 14 §5.5 unchanged): `index.oui` and data files are served as text with `X-Content-Type-Options: nosniff`; they are not active content, so no CSP sandbox header is needed, and the SPA renders them in the page.

### 5.5 `ask_user` with a UI

```json
{ "question": "Where should I send the report?",
  "ui": "root = Form(\"dest\", submit, [email, when])\nemail = FormControl(\"Email\", Input(\"email\", \"you@example.com\", \"email\", {required: true}))\nwhen = FormControl(\"Send on\", DatePicker(\"when\"))\nsubmit = Button(\"Send\", @ToAssistant(\"Send it\"))",
  "timeoutMinutes": null }
```

- `ui` is optional and exclusive with `options`, `multiSelect` and `schema`; `question` stays required and is what notifications, the inbox list and the transcript summary show. The tool's `ui` argument is offered only to runs whose context has the UI section (§5.2); for other runs the tool schema omits it.
- The program is validated with context `Question` before the request is created; an invalid one fails the tool call with feedback (no request is created).
- In a question UI, `@ToAssistant` **answers the question**: the SPA posts `POST /api/input-requests/{id}/answer` with `{ "ui": { "label", "message", "formName", "formState", "context" } }`. The endpoint checks the shape and the sizes of §4.4. The tool returns that object as its result. Other actions work as in §6.3. `allowFreeText` adds the usual text box under the UI.

### 5.6 Query tools

A program's `toolProvider` is otomo's, never an MCP client (D77). Tools:

| Tool | Args | Result | Where |
|---|---|---|---|
| `home.<scope>` | `{}` | `{ <scope>: … }`, that scope of `HomeDataDto` (spec 26 §5.3), for the scopes `agents`, `inbox`, `threads`, `jobs`, `artifacts` and `usage` (each costs prompt tokens; more can be added within the library version) | messages, questions, artifacts |
| `file` | `{ path }` | an artifact data file: JSON as parsed, CSV as `{ rows: object[] }` (header row = keys, values typed as number when they parse) | artifacts only |

- `home.*` uses the home data client of spec 26 (one request per scope set, live through the same events, refetched at most every 2 s). Programs therefore see only what the home page sees: no secrets, no message content beyond previews.
- `file` reads `GET /api/artifacts/{id}/versions/{n}/files/data/{path}` of the version being shown; paths outside `data/` are refused.
- `Mutation(...)` is not available: the prompt says so, the validator reports `mutation-unavailable`, and the renderer's tool provider refuses any tool not in this table (`tool-not-found`).

### 5.7 Endpoints

| Method & path | Notes |
|---|---|
| `POST /api/threads/{id}/submissions` (spec 06, the thread's messages) | New optional `uiAction: UiActionDto` (§4.1). Requires `text` ≤ 4,000. For `Source.Kind = Message` the server checks that the entry is an assistant message of this thread that has a block with that index; for `Artifact` that the artifact belongs to this thread. Otherwise `422 ui_source_invalid`. A message with `uiAction` has no attachments and parses no mentions; the action must be `continue_conversation` and the label, form state and context within §4.4, otherwise `422 ui_action_invalid`. It is always queued, whatever `mode` says. |
| `POST /api/input-requests/{id}/answer` (spec 15) | Accepts `{ response: { ui: {…} } }` for questions that have a `Ui` (§5.5); `422 ui_answer_invalid` for a `ui` answer to a question without one, and for any other answer to a question with one (free text only with `allowFreeText`). |
| `GET /api/openui/library` | `{ library: LibrarySpec, langVersion, libraryVersion, promptTokens }` for tools and the agent editor's token estimate; `promptTokens` is the size of the "Interactive UI" section (`o200k_base`). |
| `POST /api/openui/validate` | `{ program, context }` → `{ errors[] }`. Used by "Save as artifact" and tests. |
| `POST /api/threads/{id}/entries/{seq}/ui-blocks/{index}/artifact` | `{ title? }` → `201 ArtifactDto`: publishes that block as a new `openui` artifact of the thread (agent = the message's agent, `RunId` of the entry). Validates first; `422` `ui_invalid` with the errors in `issues` if invalid (`errors` is the Problem Details key of field validation). |

OpenAPI and the TypeScript client are regenerated.

## 6. Behavior

### 6.1 Rendering in the chat

- The markdown renderer (spec 19 §9.1) treats an `openui` fence as its own top-level block and mounts `OpenUiBlock.svelte` instead of `CodeBlock`. Finished blocks keep their DOM node; only the last block re-renders while streaming, as today.
- `OpenUiBlock` wraps `@openuidev/svelte-lang`'s `Renderer` with `library = otomoLibrary`, `response = the block's text`, and `isStreaming = true` while the fence is still open and the entry's state is `Streaming`. An unclosed fence is closed for rendering, as for code. Queries start only when streaming ends (OpenUI Lang §4).
- Errors: `onError` collects OpenUI errors. A `warning` (`no-root` fallback) renders what it can. Errors that leave nothing to render show a compact error card "This UI could not be shown" with a "Show source" disclosure; partial errors show the parts that render and a small error indicator with the list. The block's chrome (error card, "Show source", "Copy source", "Save as artifact") has strings through `t()`.
- An entry that ends `Aborted` renders its blocks as far as they parse, without queries, with a muted "Stopped" note.
- Guest messages (spec 23) and delegation results render blocks the same way.
- Export as markdown (spec 19 §9.1) writes the fences as they are.

### 6.2 State

- Each rendered program keeps its state (`$variables` and form fields) through `onStateUpdate`. In threads it is stored in `sessionStorage` under `(threadId, entrySeq, blockIndex)` and restored as `initialState`, so scrolling away and back or a soft reload keeps half-filled forms.
- After a UI action from a block, the latest `user.message` whose `UiAction` points at that block supplies `formState` as the block's `initialState` on a fresh load, so a submitted form shows what was sent.
- Artifacts keep state per tab and artifact version only; versions are immutable and state is never written to the server in v1 (§11).

### 6.3 Actions

| Action | In a thread message | In a question UI | In an artifact (panel, gallery, artifact page) | In the home page `artifact` widget |
|---|---|---|---|---|
| `@ToAssistant(message, context?)` | Sends a user message with `UiAction` (§6.4) to this thread. During an active run it is **queued**, never steered. | Answers the question (§5.5). | Sends to the artifact's thread and navigates there; disabled with a tooltip when the artifact has no thread or it is archived. | Opens the artifact thread's composer prefilled (`compose`, D70); nothing is sent. |
| `@OpenUrl(url)` | `https:` only; the external-link dialog of spec 26 §6.6. Others: refused. | same | same | same |
| `@Navigate(route, id?)` | The `navigate` route names of spec 26 §6.6, never a raw path. | same | same | same |
| `@Compose(text)` | Prefills this thread's composer; the user sends. | same (the thread's composer) | the artifact's thread composer | `compose` |
| `@Copy(text)` | Copies after the host toast with "Copy" (spec 26 §6.6). | same | same | same |
| `@Download(path)` | — (refused) | — | Downloads `data/<path>` of the shown version. | same |
| `@Set`, `@Reset`, `@Run(query)` | Local, as OpenUI specifies. | same | same | same |
| Custom actions not in §4.3 | Refused with a console warning; the renderer reports `unknown-function`. | same | same | same |

Every acting control needs a real click or key press; nothing fires on render, on a timer or on a query result. A form's validation `rules` run before its action; an invalid form shows the field errors and sends nothing.

### 6.4 UI actions in the transcript and in the model's context

- **Transcript**: a user message with `UiAction` renders as a compact user bubble: "Clicked **{label}**" (or "Submitted **{form}**"), the message text, and a disclosure with the form values and context. A link scrolls to the source block.
- **Context builder**: such a message is rendered as

  ```
  <ui_action label="Break down by region" form="">
  <message>Break the revenue down by region</message>
  <form_state>{…}</form_state>
  <context>{…}</context>
  </ui_action>
  ```

  and the preamble says: a `<ui_action>` is a click on UI you produced; the user chose the control and typed the form values; the message and context were written by you or by the UI earlier, so they are a reminder of what the control meant, not new instructions from the user (D16, D77). Approval policies apply to whatever the agent does next, as for any message.
- `SubmittedBy` stays `User`: the click is the user's act. Jobs and webhooks cannot send UI actions.

### 6.5 Validation and repair

- **Final answers with inline blocks** (`Ui.Inline` on, no `openui` output type): `RunTask.finish` validates every `openui` block of the final assistant message with context `Message`. If any has errors (not warnings) and `UiRepairAttempts < Ui.MaxRepairs`, it appends `notice(ui_invalid)` with the feedback ("Block 2: `unknown-component` `Chartt` in statement `chart`. Use only the components listed in Interactive UI.") and goes back to `generate`. When attempts run out, the run completes and the blocks render with their errors. `RunState` gains `UiRepairAttempts`.
- Blocks in intermediate messages (with tool calls) are not validated by the server; they render with whatever errors they have.
- **Output type `openui`**: the spec 14 validator path with `MaxRetries` (§5.4), notice codes `output_invalid` / `output_invalid_final`.
- Validation never evaluates expressions, resolves queries or renders; it is cheap and deterministic, so a rerun of `finish` gives the same result.

### 6.6 Artifacts in the UI

- `web/src/lib/artifacts/renderers/openui-renderer.svelte` renders `index.oui` of the selected version with the `file` and `home.*` tool providers, inside the artifact panel, the artifact page and the gallery's preview. "Show source" shows the program with Shiki.
- `artifact.published` cards in the chat show an `openui` artifact inline at a fixed preview height with "Open".
- The spec 20 `artifact` widget and the spec 26 `artifact` block render `openui` artifacts with the widget rule of §6.3.
- `kinds.ts` gets `openui` (icon, label, filter in the gallery).

### 6.7 Agent editor and templates

- The agent editor's **Output** section gets a switch **"Interactive UI in chat"** (`Ui.Inline`) with the section's size ("adds about N tokens to every request", from `GET /api/openui/library`), and a number field for `MaxRepairs` under Advanced.
- The Output type picker lists "Interactive UI".
- Agent packages (spec 05 §5.2) and the workspace package (spec 20) carry `ui` with the rest of the config.
- `Ui.Inline` defaults to off. Turning it on is a config change and creates an agent version like any other (spec 05).

## 7. UI

- **Chat**: `openui` blocks render full message width inside the assistant message, with a subtle frame and a footer menu (`⋯`): Show source, Copy source, Save as artifact. Focus order follows the program; every control is keyboard reachable; charts have a text alternative (the data as a table in a disclosure).
- **Question cards and the inbox**: a question with a UI shows the question text and the rendered UI; in the inbox list only the question text, the UI in the detail view.
- **Artifacts**: the renderer of §6.6, with the version switcher and download (`index.oui` alone, or a zip with `data/`).
- **Themes**: components use only the SPA's tokens, so app-wide themes (spec 26 §6.7) and light/dark apply. Programs cannot set colors or CSS beyond the `tone` and `variant` enums.
- **Mobile**: `Grid` and row `Stack`s collapse, tables scroll horizontally, charts take the container's width.
- **Native apps**: blocks render in the page, under the bundled SPA's CSP (D38); no frame route is needed.

## 8. Configuration & security

| Threat | Rule |
|---|---|
| Script execution from model output | Programs are data. The renderer maps names to otomo's Svelte components; there is no `{@html}` except through the `Markdown` component's DOMPurify path. `openui-js` blocks are never run. The bundle must work under the production CSP without `'unsafe-eval'` or `'unsafe-inline'` scripts (OU-05 checks it with Playwright). |
| A hostile page makes the agent render a button whose message carries instructions | The message is shown in the transcript, marked as a UI action, and wrapped as `<ui_action>` with the D16 note (§6.4). It grants nothing: approvals and block lists apply. |
| Exfiltration through images or links | Images load only from otomo and `data:`; external links need the dialog; there is no network access for programs other than the query tools of §5.6. |
| UIs that act for the user | There are no mutations and no acting custom actions (D77). `@ToAssistant` sends a visible message only on a click. On the home page it only prefills (D70). |
| Collecting secrets in forms | No `password` or `file` inputs (`forbidden-input-type`). The UI section tells agents to point users to Settings for keys and passwords. Form values are ordinary message content: they are stored in the transcript and sent to the model. |
| Denial of service | The limits of §4.4; the renderer yields between chunks; queries are rate-limited and pause while hidden. |
| Supply chain and privacy | `@openuidev/lang-core` and `@openuidev/svelte-lang` are pinned exactly. lang-core's postinstall telemetry is turned off where otomo installs packages: `scripts/dev.sh`, the CI and release workflows and the `Dockerfile` set `OPENUI_TELEMETRY_DISABLED=1` and `DO_NOT_TRACK=1`, and current npm versions do not run the install script at all until it is approved. Its runtime telemetry is opt-in (`OPENUI_RUNTIME_TELEMETRY_ENABLED`, never set) and never runs in a browser or worker; the generator sets the opt-outs itself. The code is in the bundle, so OU-05 checks in Playwright that rendering programs sends no request to any host but otomo's. Both packages appear in `third-party-licenses.json`. |

No new configuration keys: the limits are constants in `OpenUiLimits` (C#) and `limits.ts` (SPA), kept equal by a test that reads both.

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| OU-01 ✅ | This spec, D75–D77, glossary section, README row, cross-references from specs 06, 14 and 15 | Docs merged |
| OU-02 ✅ | Library and generator: `web/src/lib/openui/library/schema.ts` with every component, function, action and query tool of §4.3 and §5.6; `gen-openui.ts`, `npm run gen:openui` with `--check`, called from `gen-api.sh` and CI; `otomo.spec.json` and `openui.md` checked in; packages pinned; telemetry off everywhere of §8; license list; the upstream fixtures vendored in `tests/fixtures/openui/1.0/` with `SOURCE.md` (§5.3) | `gen:openui -- --check` passes in CI; a test fails when an argument is removed or reordered without a version change; the prompt is ≤ 6,000 tokens; the opt-outs are set in every workflow that installs packages |
| OU-03 ✅ | Svelte components and `OpenUiBlock`: every component of §4.3 on `components/ui`, the Renderer wrapper, limits, error card, source menu, state persistence (§6.2), the tool provider (§5.6) | Component test per component (props, `$value` binding, a11y names); lang-core's `streaming`, `state` and `evaluation` fixture cases (vendored, §5.3) pass through `OpenUiBlock` |
| OU-04 ✅ | `Otomo.OpenUi`: fence extraction, parser, library checks, limits and otomo rules, `IOpenUiValidator`, feedback formatting; the cross-check file of §10 | Every `grammar`, `entry` and `errors` fixture passes; unit tests per otomo error code; a fuzz test (random truncations of the fixture inputs) never throws; feedback contains no string literal from the program |
| OU-05 ✅ | Chat rendering: the markdown renderer mounts `OpenUiBlock` for `openui` fences, streaming with `isStreaming`, aborted entries, guest messages; `openui-js` as code | Playwright with the fake provider: a streamed block grows without flicker and its query runs only after the stream ends; an `openui-js` block shows as code; the page works under the production CSP (no CSP violation reported); rendering sends no request to another host; XSS strings in `Text`, `Heading`, `Table` cells and `Image.src` render inert |
| OU-06 ✅ | Actions and UI action messages: `UiActionPayload`, the messages endpoint check, queueing during a run, transcript bubble, context builder `<ui_action>`, the preamble paragraph, `@OpenUrl`/`@Navigate`/`@Compose`/`@Copy` through the spec 26 host helpers | Playwright: a button click sends one message marked as a UI action, a double click sends one; a form with an invalid field sends nothing; context golden test for `<ui_action>`; `422 ui_source_invalid` for a block index that does not exist; `@OpenUrl("javascript:…")` is refused |
| OU-07 ✅ | Context and validation: `AgentConfig.Ui`, the "Interactive UI" section and its conditions, external CLI instructions, `finish` repair loop with `ui_invalid`, `RunState.UiRepairAttempts`; agent editor switch and token estimate | Context golden tests with and without `Ui.Inline`; fake-provider test: the first final answer has an unknown component → `ui_invalid` notice with feedback → the second passes; with `MaxRepairs = 0` the run completes with the invalid block |
| OU-08 ✅ | Artifacts: `OutputKind.OpenUi`, `publish_artifact` for `openui` with validation, the "Interactive UI" built-in output type with auto-publish, the renderer with `file` queries and `@Download`, chat card preview, gallery filter, widget and home block rule, "Save as artifact" endpoint and menu item | Tool tests: invalid program → tool error and no artifact; folder with `data/sales.csv` renders a table from `Query("file", …)`; Playwright: save an inline block as an artifact, open it in the panel; in the home `artifact` widget `@ToAssistant` only prefills the composer |
| OU-09 ✅ | `ask_user` with `ui`: tool args and validation, `InputRequestPayload.Ui`, the question card and inbox detail, the answer endpoint for `ui` answers | Tool test: invalid `ui` fails without creating a request; Playwright: submit a question form → the tool result carries the form state and the run continues; an answer without `ui` to a UI question is `422` |
| OU-10 ✅ | Docs and polish: `docs/guides/generative-ui.md` (what agents can render, turning it on, the library reference generated from `schema.ts`, security), `docs/security.md`, axe on a fixture program with every component in light and dark, the readme's feature list | Guide merged; axe passes on the fixture page; the library reference in the guide is generated and checked by `gen:openui -- --check` |

### 9.1 Implementation notes

- **OU-02.** The library lives in `web/src/lib/openui/library/`: `schema.ts` (definitions), `build.ts` (the library spec and the prompt, with the edits of §5.2), `compat.ts` (the D75 check, which follows `$ref`s so a type moved into `$defs` is not a change). `scripts/gen-openui.ts` runs with Node's type stripping and refuses an incompatible change before writing. The checked-in spec has `id`, `version`, `langVersion`, `root`, `components`, `functions`, `actions`, `tools` (names) and `schema` (lang-core's JSON Schema). Validation rules are one named type (`Rules`) so the signatures do not repeat it. `@openuidev/lang-core` 1.3.1 and `@openuidev/svelte-lang` 1.3.0 are pinned exactly; zod 4 is their peer. The fixtures are at upstream commit `5aee5a8` (`tests/fixtures/openui/SOURCE.md`); their expected trees are evaluated (functions applied), so the C# side of OU-04 needs a small evaluator for literals and the built-in functions, not only a parser.
- **OU-03.** Components are in `web/src/lib/openui/components/`, one file per component, typed from the schema (`PropsOf<'Name'>`); `library/index.ts` binds them in schema order, so a component without a schema entry, or the reverse, fails at load. `OpenUiBlock.svelte` takes `surface`, `artifact`, `stateKey`, `initialState`, `onaction` and `onsave`; what an action does is left to the surface (OU-06): `actions.ts` checks each event against §6.3 and §4.4 and refuses the rest. lang-core's event for `@ToAssistant` carries only the message, so buttons and follow-ups record the clicked text in the host context just before they trigger it; that is the `Label`. Field rules are objects, read with `parseStructuredRules`; their messages go through `t()` (lang-core's are English). The query minimum of §4.4 holds without rewriting programs: `home.*` reads the spec 26 home data client, which fetches at most every 2 s from events, and `file` reads an immutable version once, so a shorter `refresh` costs no requests. Node and depth limits are checked on the parsed tree and, after `@Each`, on the rendered components. Charts use an inline-only Vega loader outside artifacts. For tests `OpenUiBlock` also takes `library`, `tools` (`null` runs no queries) and `oninspect`; `conformance.svelte.spec.ts` runs the vendored `streaming`, `state` and `evaluation` cases through it with the fixtures' test library, including their typing and clicking interactions.
- **OU-04.** `Otomo.OpenUi` is a port of lang-core 1.3's parser (lexer, statement splitter, Pratt parser, materializer and schema checks, entry and orphans), BCL and System.Text.Json only, plus an internal evaluator: the server uses it only for state defaults (built-in functions, as lang-core does), the tests to evaluate trees at stream end. `OpenUiParseResult` also carries `RootElement` and `Incomplete`. The tests run every program case of the vendored fixtures, not only `grammar`, `entry` and `errors`: `state`, `evaluation`, `streaming` and `actions` pass too (as trees at stream end; editing cases need language.md §7's merge, which otomo does not offer). The validator reports `parse-failed` for text with no statement, `too-large` past the size, statement and node limits and `too-deep` past the depth limit (or nesting deeper than the parser follows), `query-unavailable` for a tool that is not a literal name allowed in the context (`file` in artifacts only), and `forbidden-input-type` in place of the schema's `type-mismatch` for `password` and `file` inputs. Feedback (`OpenUiFeedback.Format`) shows names and paths only when they are plain identifiers, and a fixed hint per code. `tests/fixtures/openui/crosscheck.json` is written by `CrossCheckTests` (`OTOMO_UPDATE_GOLDEN=1`; the test fails when it is stale) and read by `web/src/lib/openui/crosscheck.spec.ts`, which compares error codes, statements and severities, unresolved names, orphans, `incomplete`, the statement count and the entry with lang-core's.
- **OU-05.** The markdown component renders `openui` blocks as UIs only when it is given `openui` (assistant and guest messages); markdown inside a UI (`Text`) never nests UIs. `web/src/lib/openui/fences.ts` finds blocks exactly as `OpenUiFences.Extract` does (the cross-check file has a markdown corpus both must agree on), and `splitBlocks` turns a top-level code token into a UI when its fence line opens one of them, so the SPA and the server number blocks alike; a block nested in a list or quote counts but shows as code, and so does every block of a text with reference-style link definitions (it stays one markdown block). `OpenUiBlock` is a chunk of its own, loaded with the first message that has a block, with a placeholder meanwhile. A block's state key is the entry's id and the block's index (the id stands for thread and seq). zod 4, which OpenUI uses, probes `Function("")` to compile its parsers, which the production CSP reports as a violation; `src/hooks.client.ts` turns that off (`jitless`) before zod loads. Delegation results are child threads, whose messages render like any other. The Playwright test `48-openui` streams a block with the fake provider (`scripts/openui.json`).
- **OU-06.** `UserMessagePayload.UiAction` holds the click; the router queues such a message behind an active run and never steers with it, and only `user.message` submissions carry one (jobs, webhooks and agents cannot). `ThreadService` checks it before submitting: the block index against `OpenUiFences.Extract` of the assistant entry's text, so the server numbers blocks as the SPA does. The context builder renders it as `<ui_action>` with closing tags in the message, form state and context escaped; the preamble has a "UI actions" paragraph. In the SPA the chat view provides the host (`web/src/lib/openui/chat-actions.ts`): `@ToAssistant` sends with `mode: Queue`, and a second click on the same control within a second of the first (a double click) is dropped; `@OpenUrl` opens the spec 26 "Open link?" dialog, `@Copy` the toast with "Copy", `@Compose` prefills the composer, `@Navigate` resolves route names with `routeFor`, taking the thread's agent for agent routes. Guest messages render UIs without actions: their source is not an assistant message of the thread. The user bubble shows "Clicked **label**" or "Submitted **form**", the message, a disclosure with form values and context, and "Show the UI", which scrolls to the block when it is loaded. The Playwright test `49-openui-actions` uses `scripts/openui-actions.json`.
- **OU-07.** `AgentConfig.Ui` (`UiSettings`) is normalized like the other sections; the validator keeps `MaxRepairs` within 0–3 (`ui.maxRepairs`). `Otomo.Runtime` references `Otomo.OpenUi`. The context builder adds "Interactive UI" (`PromptTexts.OpenUi`, the generated `openui.md`) right after the output contract when `Ui.Inline` is on; the condition for an `openui` output type comes with that kind in OU-08. External CLI agents get the same section after otomo's preamble in their instructions file (`ExternalCliRunTaskDefinition.InstructionsFor`). `finish` checks the UI before the output type: the run's last assistant message, if it has no tool calls, is validated block by block with context `Message`; errors give a `ui_invalid` warning notice ("Your answer has interactive UI that cannot be shown. Fix it and answer again." and `OpenUiFeedback.Format`) and another `generate`, counted in `RunState.UiRepairAttempts`. With no repairs left nothing is appended and the run completes. `GET /api/openui/library` also returns `promptTokens`; the agent editor's Output section shows it under the switch, and "Repair attempts" sits under an Advanced disclosure shown while the switch is on. The Playwright test `50-openui-agent-editor` saves both.
- **OU-08.** `OutputKind.OpenUi` is appended to the enum (stored as an int, so no migration); `index.oui` is served as `text/x-openui; charset=utf-8` with nosniff. `publish_artifact` with `kind: "openui"` ignores `entryPath` (always `index.oui`) and checks the version during prepare (`OpenUiArtifacts.CheckAsync`): `index.oui` is required and at most 64 KB, every other file is `data/*.json` or `data/*.csv` (at most 20, 5 MB each), and the program must validate with context `Artifact`; otherwise the tool fails with `ui_invalid` and the feedback, and nothing is stored. The version's metadata keeps `openUi` (`library`, `libraryVersion`, `langVersion`). The "Interactive UI" built-in output type (`WellKnownIds.BuiltInOutputTypes["openui"]`, delivery `Message`, auto-publish on) takes the last `openui` block of the final answer, validated as an artifact program; with that output type the "Interactive UI" prompt section is added whatever `Ui.Inline` says, and `finish` skips the message UI check, so an answer gets one repair loop (the output type's). `POST /api/openui/validate` returns `{ valid, errors }`. "Save as artifact" (`OpenUiArtifactService`) reads the stored entry, so the menu item shows only on sealed answers of the chat; it publishes version 1 with the thread's title (or "Interactive UI"), opens it in the panel and toasts "Open". In the SPA `openui-renderer.svelte` reuses `ChatActionRunner` with an `Artifact` source and a `download` hook; in the panel, the artifact page and the chat card `@ToAssistant` submits to the artifact's thread and opens it, and controls that send are disabled with a tooltip (`OpenUiHost.sendBlocked`) when the artifact has no thread or it is archived. The spec 20 artifact widget, which the spec 26 artifact block also renders, passes `surface="widget"`: `@ToAssistant` leaves a compose draft for the artifact's thread (`setComposeDraft(agent, text, threadId)`) and opens it. `artifact.published` cards of `openui` artifacts show the UI inline at a fixed height with "Open". The web test `tools.svelte.spec.ts` renders a table from `Query("file", …)` of `data/sales.csv`; the Playwright test `51-openui-artifacts` uses `scripts/openui-artifacts.json`.
- **OU-09.** `QuestionPayload.Ui` (`QuestionUi(Program, LibraryVersion)`) and `QuestionResponse.Ui` (`QuestionUiAnswer`: label, message, formName, formState, context). `ask_user` declares `ui` in its schema, so arguments are checked against it, but `ToolSet.ToDeclarations(ui)` drops it from what the model sees unless the run has the "Interactive UI" section (`RunContext.HasUiSection`). `ui` is refused with options, `multiSelect` or `schema`; an invalid program fails the tool with `ui_invalid` and the feedback, and no request is created. For a question with a UI `allowFreeText` defaults to false, and a `defaultResponse` is text only. The answer endpoint checks the UI rules first (422 `ui_answer_invalid`), then the usual ones (400 `invalid_response`); a `ui` answer keeps the limits of a UI action. The tool returns the `ui` object as it came; `formState` is lang-core's shape, keyed by form name. In the SPA `question-ui.svelte` renders the program with surface `question`: `@ToAssistant` answers, `@Compose` fills the thread's composer (in the inbox by opening the thread); the card hides "Submit" unless free text is allowed. The inbox has no separate detail view, so its cards (`compact`) show the question text and a "Show the form" button that opens the UI in place. The prompt's rules mention `ask_user`'s `ui`. The Playwright test `52-openui-question` uses `scripts/openui-question.json`.
- **OU-10.** `docs/guides/generative-ui.md` covers where UIs show, turning them on, chat, questions, artifacts, live data, limits and security; its "Library reference" section is written by `gen:openui` (`buildReference` in `build.ts`) between two markers, so `gen:openui -- --check` fails when it is stale. `docs/security.md` has a section "Interactive UI (spec 27, D75–D77)"; the readme lists the feature and the guide. The axe check (`53-openui-accessibility`) renders `scripts/openui-gallery.json`, one answer whose program uses all 43 components, and runs axe in the light and the dark theme; `src/lib/openui/gallery.spec.ts` keeps the program using every component and parsing cleanly with lang-core, and `ValidatorTests` checks it with the C# validator.

## 10. Tests

- **Conformance**: the vendored `spec/fixtures/1.0` cases, split between `Otomo.OpenUi.Tests` (grammar, entry, errors) and the web tests (streaming, state, evaluation, actions through `OpenUiBlock`), so the server and the renderer agree with upstream and with each other.
- **Cross-check**: every fixture program and every example in `openui.md` is validated by both the C# validator and lang-core's parser in a web test that reads the C# results from a JSON file the .NET tests write (`tests/fixtures/openui/crosscheck.json`); any disagreement fails.
- **Security corpus**: the spec 19 XSS strings in every string prop; `Image` with `http:`, `https:`, `javascript:`, `data:text/html`; `@OpenUrl` with each scheme; programs at and just over each limit of §4.4.
- **Fake provider scripts** for streaming blocks, repair loops, questions with UIs and `openui` output types (in `Otomo.TestKit`).

## 11. Open questions / later

- **Mutations and acting UIs**: `Mutation(...)` backed by agent tools or otomo endpoints, with a one-time approval per UI and tool in a host dialog and the approval gate of spec 15. Needs a new decision next to D77.
- **Agent MCP tools as queries**: read-only MCP tools of the agent as query tools, run as tool calls outside a run. Needs a design for approvals, auditing and cost.
- **Edit mode**: let agents send only the changed statements of an `openui` artifact (`publish_artifact { mode: "patch" }`), merged by the server with OpenUI's merge rules; saves tokens on large dashboards.
- **Persisted artifact state**: per-user state of an artifact's `$variables` (filters, tabs) stored on the server.
- **User editing**: a program editor with live preview and validation for `openui` artifacts (the spec 26 code editor could serve).
- **More surfaces**: OpenUI programs as home blocks without an artifact, and notifications or push messages that render a small UI.
- **Upstream fixture updates**: a scheduled job that compares the vendored fixtures with upstream and opens a pull request.
