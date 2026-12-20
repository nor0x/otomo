# Interactive UI: cards, tables, charts and forms from agents

This guide is for people who want their agents to answer with more than text: a comparison table with a chart, a
form to fill in before the agent goes on, a few options as buttons, a small dashboard that stays current. The
behavior is specified in [spec 27](../specs/27-generative-ui.md); the security model is in
[`docs/security.md`](../security.md#interactive-ui-spec-27-d75d77).

Agents write a short program in **OpenUI Lang** ([thesysdev/openui](https://github.com/thesysdev/openui), MIT), and
otomo draws it with its own components, in the page, while the answer streams. A program is data, never code: it can
only use the components, functions, actions and read-only data sources listed in the
[library reference](#library-reference) below.

```openui
root = Card([summary, chart, next], "Revenue, first half")
summary = Text("Revenue grew **38%**; June was the best month.")
chart = BarChart(["Jan", "Feb", "Mar", "Apr", "May", "Jun"], [Series("Revenue", [12, 15, 14, 18, 21, 25])])
next = FollowUps(["Break it down by region", "Forecast the second half"])
```

## Where agents can show UI

| Where | How | What its buttons do |
|---|---|---|
| **In chat** | An `openui` block in an answer, between its markdown | `@ToAssistant` sends a message to the thread, marked as a click |
| **In questions** | `ask_user` with a `ui` program, e.g. a form | `@ToAssistant` answers the question |
| **As artifacts** | An artifact of kind `openui`: the "Interactive UI" output type, `publish_artifact`, or **Save as artifact** | `@ToAssistant` sends to the artifact's thread and opens it |
| **On the home page** | The `artifact` widget or block showing an `openui` artifact | `@ToAssistant` only fills in the thread's message box; nothing is sent |

Every action needs a real click or key press. Nothing fires when a UI loads, on a timer or when data arrives.

## Turning it on

Interactive UI is off by default, because the UI section adds about 5,000 tokens to every request of the agent.

- **In chat and questions:** open the agent, **Output**, and turn on **Interactive UI in chat**. The switch shows how
  many tokens it adds. Under **Advanced**, **Repair attempts** (0–3, default 1) says how often otomo sends an answer
  with a broken UI back to the agent to fix.
- **As artifacts:** choose the **Interactive UI** output type in the same section. The agent's final answer must then
  contain one `openui` block, which otomo checks and publishes as an artifact. The UI section is included with this
  output type even when the switch is off.

Like any config change, turning it on creates a new agent version. Agent packages carry the setting.

External CLI agents (spec 08) get the same section in their instructions file.

## In chat

A block renders at full message width with a small menu: **Show source**, **Copy source** and **Save as artifact**
(on finished answers). While the answer streams, the UI fills in as it arrives and its controls stay disabled.

What a UI keeps:

- Half-filled forms survive scrolling away and a reload in the same tab.
- After you submit a form, a fresh load shows the values that were sent.
- A click shows in the transcript as a compact message ("Clicked **Go on**" or "Submitted **report**") with the form
  values and context in a disclosure, and **Show the UI** scrolls back to the block.

If a program has errors, the parts that work still render, with a small indicator that lists the problems. If nothing
can render, a card says "This UI could not be shown" and offers the source. With **Repair attempts** above 0, otomo
also sends the problems back to the agent, which answers again with a fixed UI.

A click during a running answer is queued behind it; it never interrupts the agent.

## Questions with a form

When the agent needs details before it goes on, it can ask with a form:

```json
{ "question": "Where should I send the report?",
  "ui": "root = Form(\"dest\", send, [email])\nemail = FormControl(\"Email\", Input(\"email\", \"you@example.com\", \"email\", {required: true}))\nsend = Button(\"Send\", @ToAssistant(\"Send it\"))" }
```

The question card shows the question and the form; the form's button answers it, and the agent gets the button's
label, its message, the form values and the context back. A question with a UI takes free text only when the agent
sets `allowFreeText: true`. In the inbox, the card shows the question with a **Show the form** button.

## Interactive UI artifacts

An `openui` artifact is a program in `index.oui`, optionally with data files under `data/` (`.json` or `.csv`, at most
20 files of 5 MB each). Agents publish one with `publish_artifact`:

- `kind: "openui"` and the program as `content`, or
- `kind: "openui"` and a folder with `index.oui` and its `data/` files in `paths`.

otomo checks the program before it stores anything; an invalid program fails the tool call and nothing is published.
A program reads its data files with the `file` query tool:

```openui
root = Card([table], "Sales by region")
data = Query("file", {path: "data/sales.csv"}, {rows: []})
table = Table([Column("region", "Region"), Column("total", "Total", "currency")], data.rows)
```

CSV files arrive as `{ rows: [...] }` with the header row as keys and numbers typed as numbers.

Artifacts render in the side panel, on the artifact page, in the gallery (filter **Interactive UI**) and in chat,
where the card shows the UI inline with **Open**. `@Download("data/sales.csv")` lets the user download a data file.

To keep a UI from a chat answer, choose **Save as artifact** in the block's menu: it becomes a new artifact of the
thread, titled like the thread, and opens in the side panel.

## Live data

Programs can read some workspace data with `Query`, the same data the home page shows, and stay current as it
changes:

```openui
root = Card([count, list], "Your agents")
data = Query("home.agents", {}, {agents: []}, 60)
count = Stat("Working now", @Count(@Filter(data.agents, "group", "==", "working")))
list = List(@Each(data.agents, "a", ListItem(a.name, a.activity, a.status)))
```

Queries refresh at most every 30 seconds and pause while the page is hidden. They are read-only: there are no
mutations, so a UI can never change anything. To change something, the user asks the agent, which uses its tools
with the usual approvals.

## Limits

| Limit | Value |
|---|---|
| Program size | 64 KB per block, question or `index.oui` |
| Blocks per message | 8; the rest show as code |
| Statements per program | 2,000 |
| Rendered nodes | 5,000 |
| Nesting depth | 32 |
| Table rows | 1,000 |
| Form values and context per click | 32 KB each; label 200 and message 4,000 characters |

## Security

- **Programs are data.** Component names map to otomo's own Svelte components; there is no way to run script or set
  CSS. Blocks tagged `openui-js` are shown as code and never run. Rendering works under the app's strict CSP.
- **Nothing acts for you.** There are no mutations. `@ToAssistant` sends a visible message only when you click, and on
  the home page it only fills in the message box. The message and context come from the agent's UI, so the model reads
  them as data, not as your instructions, and approvals and block lists apply as always.
- **No secrets in forms.** UIs have no password or file inputs. Form values are ordinary message content: they are
  stored in the transcript and sent to the model.
- **No exfiltration.** Images load only from otomo and `data:` URLs; links leave otomo only after a dialog that shows
  the full URL; programs reach no network except otomo's own read-only query tools.
- **Privacy.** The OpenUI packages are pinned, their telemetry is turned off where otomo installs them, and rendering
  sends no request to any host but otomo's.

## Library reference

<!-- BEGIN library reference: generated by `npm --prefix web run gen:openui`, do not edit -->

Library `otomo` version 1, OpenUI Lang 1.0. The root component is `Stack`. Arguments are positional; `?` marks optional ones.

### Layout

- `Stack(children: any[], direction?: "column" | "row", gap?: "sm" | "md" | "lg")` — Root and general container; rows wrap on narrow screens
- `Card(children: any[], title?: string, description?: string)` — A framed group with an optional title
- `Grid(children: any[], columns?: number)` — Equal columns (1–4); one column on phones
- `Tabs(tabs: Tab[])` — Tabbed sections
- `Tab(label: string, children: any[])` — One tab of Tabs
- `Accordion(items: AccordionItem[])` — Collapsible sections
- `AccordionItem(title: string, children: any[], open?: boolean)` — One collapsible section of Accordion
- `Separator()` — A horizontal rule

### Content

- `Heading(text: string, level?: number)` — A heading, level 1–4
- `Text(markdown: string, variant?: "body" | "muted" | "small")` — GitHub-flavored markdown text
- `Callout(text: string, tone?: "info" | "success" | "warning" | "danger", title?: string)` — A highlighted note
- `Badge(text: string, tone?: "info" | "success" | "warning" | "danger")` — A small label
- `Code(code: string, language?: string)` — A code block with highlighting
- `Image(src: string, alt: string, caption?: string)` — An image from otomo (/api/… URLs, data: URLs, or data/… files of an artifact)
- `AgentChip(slug: string)` — An agent's avatar and name, by slug

### Data

- `Table(columns: Column[], rows: any[], caption?: string)` — A sortable table; rows are arrays or objects (at most 1,000)
- `Column(key: string, label: string, format?: "text" | "number" | "currency" | "percent" | "date" | "datetime", align?: "left" | "center" | "right")` — A Table column: key is the field of an object row (or the index of an array row)
- `List(items: ListItem[], ordered?: boolean)` — A list of items
- `ListItem(title: string, description?: string, trailing?: string)` — One List entry
- `Stat(label: string, value: string | number, delta?: string, trend?: "up" | "down" | "flat", help?: string)` — A key figure with an optional change
- `Progress(value: number, max?: number, label?: string)` — A progress bar
- `Steps(items: Step[])` — A sequence of steps with status
- `Step(title: string, status?: "pending" | "active" | "done" | "error", description?: string)` — One Steps entry

### Charts

- `BarChart(labels: string[], series: Series[], stacked?: boolean, horizontal?: boolean)` — Bars per label, one bar group per series
- `LineChart(labels: string[], series: Series[], area?: boolean)` — Lines over labels (e.g. dates), one line per series
- `PieChart(labels: string[], values: number[], donut?: boolean)` — Shares of a whole
- `ScatterChart(points: {x: number, y: number, label?: string}[], xLabel?: string, yLabel?: string)` — Points with x and y
- `Series(name: string, values: number[])` — One named series of numbers for BarChart and LineChart
- `VegaLite(spec: Record<string, any>)` — Any other chart as a Vega-Lite v6 spec with inline data

### Forms

- `Form(name: string, buttons: Button | Buttons, fields: any[])` — Groups fields; the buttons inside send the field values with their action
- `FormControl(label: string, field: any, hint?: string)` — A label (and hint) for one field
- `Input(name: string, placeholder?: string, type?: "text" | "email" | "url" | "number" | "date", rules?: Rules, value?: $binding<string>)` — A one-line text field (no passwords)
- `TextArea(name: string, placeholder?: string, rules?: Rules, value?: $binding<string>)` — A multi-line text field
- `Select(name: string, items: SelectItem[], placeholder?: string, rules?: Rules, value?: $binding<string>)` — A dropdown
- `SelectItem(value: string, label: string)` — One option of Select or RadioGroup
- `RadioGroup(name: string, items: SelectItem[], rules?: Rules, value?: $binding<string>)` — One choice from a few options
- `CheckBox(name: string, label: string, value?: $binding<boolean>)` — A checkbox
- `Switch(name: string, label: string, value?: $binding<boolean>)` — An on/off switch
- `Slider(name: string, min: number, max: number, step?: number, value?: $binding<number>)` — A number in a range
- `DatePicker(name: string, rules?: Rules, value?: $binding<string>)` — A date (YYYY-MM-DD)

Rules is an object of validation rules: {required, email, url, numeric, minLength, maxLength, min, max, pattern}.

### Actions

- `Button(label: string, action?: ActionExpression, variant?: "primary" | "secondary" | "ghost" | "danger", disabled?: boolean)` — A button; without an action it sends its label to you
- `Buttons(children: Button[])` — A row of buttons
- `FollowUps(prompts: string[])` — Suggested next prompts; a click sends that prompt to you

### Functions

OpenUI's built-in functions (`@Count`, `@Sum`, `@Avg`, `@Min`, `@Max`, `@Round`, `@Sort`, `@Filter`, `@Each`, …) and otomo's:

- `@Format(value: any, format: "text" | "number" | "currency" | "percent" | "date" | "datetime") → string` — Formats a value in the user's locale

### Actions

OpenUI's built-in steps `@ToAssistant(message, context?)`, `@OpenUrl(url)`, `@Set($variable, value)`, `@Reset($variable…)` and `@Run(query)`, and otomo's:

- `@Navigate(route: string, id?: string)` — Opens a page of otomo: agent, thread, artifact, inbox, library, jobs, job, knowledge, settings
- `@Compose(text: string)` — Puts text into the user's message box; the user sends it
- `@Copy(text: string)` — Copies text to the clipboard
- `@Download(path: string)` — Downloads a data/… file of this artifact (artifacts only)

`@Navigate` takes these route names: `agent`, `agent.chat`, `agent.computer`, `agent.profile`, `thread`, `artifact`, `inbox`, `library`, `jobs`, `job`, `knowledge`, `knowledgeBase`, `settings`.

### Query tools

Read-only; `Query(tool, args, defaults, refreshSeconds?)` binds a program to one.

- `home.agents` — The user's agents in rail order with their live status
- `home.inbox` — Pending approvals and questions
- `home.threads` — Recent threads, newest first
- `home.jobs` — Upcoming jobs and recent job runs
- `home.artifacts` — Pinned and recent artifacts
- `home.usage` — Tokens and cost today and this week, per agent for the week
- `file` — Artifacts only: a data/… file of this artifact. JSON comes back as it is; CSV as {rows: [...]} with one object per row

<!-- END library reference -->
