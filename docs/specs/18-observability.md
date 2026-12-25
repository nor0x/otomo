# 18 — Observability & logs

## 1. Goal & scope

Make it easy to see what agents did and why: structured logs per agent/run/sandbox, a trace view of every run (steps, model calls, tool calls, tokens, cost, timing, durable phases), usage and cost reports, and standard OpenTelemetry export.

**In scope:** logging setup (Serilog), the database log sink and retention, OpenTelemetry traces and metrics (GenAI semantic conventions through Microsoft.Extensions.AI), the run trace API, usage aggregation, log and trace UIs, diagnostics.

**Out of scope:** external monitoring stacks (users can point OTLP at their own collector).

## 2. Depends on

- 02 (`LogEvent`, `UsageRecord`, `Run`, `RunStep`, `ToolCall`), 03, 04 (metering, `UseOpenTelemetry`), 06, 07.

## 3. Concepts

Trace, usage record, log event (glossary). Every run has a root activity `otomo.run` whose trace ID is stored on the run (`Run.TraceId`, added here) and on its log events.

## 4. Data model

- `LogEvent`, `UsageRecord` and `Run.TraceId` from spec 02.
- No span storage in v1: the run trace view is built from `runs`, `run_steps`, `tool_calls`, `usage_records`, `input_requests` and durable task rows, which already hold everything the UI needs. Full spans go to OTLP if configured.

## 5. Contracts

### 5.1 Logging
- Serilog via `Serilog.AspNetCore`; sinks: console (compact JSON in production, pretty in development), rolling file `DataDir/logs/otomo-.log` (14 files), and `DatabaseLogSink` (batched writes to `log_events`, level ≥ `Information` by default, plus all levels for categories `Otomo.Runtime`, `Otomo.Sandbox`, `Otomo.Knowledge` when enriched with an agent).
- Enrichment through `ILogger` scopes: `AgentId`, `RunId`, `SandboxId`, `WorkspaceId`, `TraceId`. The runtime opens a scope for each phase execution.
- Sandbox build/setup output and external CLI stderr are logged as `LogEvent`s with `SandboxId` (category `Sandbox.Build`, `Sandbox.Setup`, `ExternalCli`).

### 5.2 Telemetry
- `ActivitySource`s: `Otomo.Runtime` (`otomo.run`, `otomo.step`, `otomo.tool`), `Otomo.Durable` (spec 07), `Otomo.Models` (MEAI `UseOpenTelemetry`, GenAI conventions: `gen_ai.request.model`, `gen_ai.usage.input_tokens`, ...), `Otomo.Sandbox`, `Otomo.Knowledge`, ASP.NET Core and HttpClient instrumentation.
- Meters: `otomo.runs.active`, `otomo.runs.duration`, `otomo.tool.calls` (by tool, status), `otomo.model.tokens` (by model, direction), `otomo.model.cost_usd`, `otomo.sandbox.running`, plus `Otomo.Durable` metrics.
- Export: OTLP when `Otomo:Telemetry:OtlpEndpoint` is set (traces, metrics, logs). Prompt/response content only with `Otomo:Telemetry:CaptureContent=true`.

### 5.3 Endpoints

| Method & path | Notes |
|---|---|
| `GET /api/logs` | `?agentId=&runId=&sandboxId=&level=&q=&from=&to=&cursor=` (newest first) |
| `GET /api/runs/{id}/trace` | `RunTraceDto`: run, timeline items (step start/end, model call with model, tokens, cost, latency, finish reason; tool call with status, duration, approval wait time; input requests; durable restarts; errors), totals |
| `GET /api/usage` | `?from=&to=&groupBy=day\|agent\|model\|purpose` → rows `{ key, inputTokens, outputTokens, cachedInputTokens, costUsd, calls }` |
| `GET /api/usage/summary` | today, last 7 days, last 30 days, top agents |
| `GET /api/diagnostics` | versions, data dir, DB provider and size, blob store size, sandbox engine, scheduler stats (running/sleeping tasks), uptime |

The `purpose` groups are the `ModelPurpose` values; spec 31 adds `Memory` for memory capture and reflection (their embeddings count as `Embedding`).

## 6. Behavior

- **Retention**: a daily job deletes `log_events` older than `Workspace.Settings.RetentionDays` (default 30) and `usage_records` older than 400 days (aggregates are recomputed on the fly; no rollup tables in v1).
- **Sensitive data**: the database sink drops properties named like `*token*`, `*secret*`, `*password*`, `*apikey*`; message content is never logged at `Information` or above.
- **Errors in runs** are logged at `Warning` (expected failures such as tool errors) or `Error` (unexpected exceptions), always with `RunId`.

## 7. UI

- **Run trace** (`/runs/{id}`, also a "Trace" tab next to any run in chat): waterfall timeline (rows for steps, model calls, tool calls, waits), each row expandable to details (arguments, result preview, tokens, cost, error), totals header (duration, active vs waiting time, tokens, cost), link to the thread and to logs filtered by run.
- **Logs** page and agent "Logs" tab: virtualized table with level filter, search, time range, live tail toggle (polling every 2 s while open), expandable properties.
- **Usage** page: cost and tokens per day (stacked by agent or model), top agents table, per-model table; uses the `dataviz` conventions from the design system.
- **Settings → Diagnostics**: `/api/diagnostics` output, durable task list (spec 07 DH-12), "Download diagnostics bundle" (logs of last 24 h + diagnostics JSON, secrets redacted).

## 8. Configuration & security

| Key | Default |
|---|---|
| `Otomo:Telemetry:OtlpEndpoint` | (unset) |
| `Otomo:Telemetry:CaptureContent` | `false` |
| `Otomo:Logging:DatabaseMinimumLevel` | `Information` |
| `Serilog:*` | standard Serilog configuration overrides |

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| OB-01 ✅ | Serilog setup, file/console sinks, scopes, redaction | Logs carry `AgentId`/`RunId` inside runs; redaction test |
| OB-02 ✅ | `DatabaseLogSink` with batching and retention job | 10,000 log events/s do not block request threads (bounded channel, drop-oldest with a counter) |
| OB-03 ✅ | OpenTelemetry wiring, activity sources, meters, OTLP export option, `Run.TraceId` | Spans visible with an in-memory exporter; trace ID stored on the run |
| OB-04 ✅ | `GET /api/runs/{id}/trace` builder | Golden test from a scripted run with tools, approval and fallback |
| OB-05 ✅ | Usage endpoints | Aggregation tests on SQLite and PostgreSQL |
| OB-06 ✅ | Diagnostics endpoint + bundle | Bundle contains no secret values (test) |
| OB-07 ✅ | UI: run trace, logs, usage, diagnostics; also wires the dashboard's `usage` widget (spec 20 §9.1: `web/src/lib/components/home/widgets/usage-widget.svelte` shows "available with spec 18" until then) | Playwright on fixture data |

### 9.1 Implementation notes

Clarifications made while implementing; they do not change the behavior above.

- **Logging setup** (`Otomo.Server/Observability`):
  - Console and file use the levels of `Serilog:MinimumLevel` (a level, or `Default` + `Override`) over otomo's defaults (`Information`; `Microsoft.AspNetCore`, `Microsoft.EntityFrameworkCore` and `System.Net.Http.HttpClient` at `Warning`). The other `Serilog:*` keys are read with `ReadFrom.Configuration`; the `Logging:LogLevel` section is not used.
  - The logger lets every level of `Otomo.Runtime`, `Otomo.Sandbox` and `Otomo.Knowledge` through, so the database sink can keep them; console and file still filter them by the configured levels.
  - The file sink writes compact JSON to `DataDir/logs/otomo-<date>.log`, one file per day, 14 kept.
  - Every `ILogEventSink` registered in the services is added to the logger (the database sink; tests add collecting sinks).
- **Scopes:** every phase of `otomo.run`, `otomo.tool` and `otomo.title` (and their `OnAbortAsync`) runs in a scope with `WorkspaceId`, `AgentId`, `ThreadId`, `RunId` (not for titles) and `ToolCallId` (tool calls) (`RuntimeLogScope`). Scope values become properties of every log line written meanwhile, whatever its category.
- **Database sink** (`DatabaseLogSink`, `DatabaseLogWriter`):
  - `Emit` only filters and puts the event into a bounded queue (`Otomo:Logging:DatabaseQueueCapacity`, default 10,000; drop-oldest). Dropped events are counted (`DatabaseLogSink.Dropped`, metric `otomo.logs.dropped` on the meter `Otomo.Server`).
  - The writer starts writing once migrations are applied, in batches of `Otomo:Logging:DatabaseBatchSize` (default 500), and flushes the queue on shutdown (5 s at most). A batch that fails is dropped and reported to Serilog's self log; events written by the writer's own database calls are not stored.
  - The logger's minimum level is the lower of the console level and `DatabaseMinimumLevel`, so the database gets `Information` even when the console shows only warnings.
  - Columns: `WorkspaceId`, `AgentId`, `RunId`, `SandboxId`, `TraceId` come from the scope properties of the same name (`TraceId` falls back to the current activity's trace); `Category` is the source context; `Message` is the rendered message; all other properties go to `Properties` as a JSON object.
- **Retention** (`Retention.RunAsync`, run by `RetentionService` after startup and then daily): log events without a workspace follow the default workspace's `RetentionDays`.
- **Traces** (`RuntimeTelemetry`, `OtomoTelemetry`):
  - `Run.TraceId` was already part of spec 02's schema and the `Initial` migrations, so OB-03 needed no migration.
  - The `start` phase starts `otomo.run` as the root of a new trace and keeps its trace and span IDs in the run state; `RunStarted` projects the trace ID onto the run. Without a listener the IDs are generated anyway, so logs can still name the trace.
  - Each `generate` phase is an `otomo.step` span, the `compact` phase an `otomo.compact` span (model-call spans of `Otomo.Models` nest under them), each tool call's `execute`/`resume` an `otomo.tool` span. They are parented by the stored IDs, not by the current activity, so a run stays one trace across phases, sleeps and tool tasks. The harness's own `durable.phase` spans stay in their own traces.
  - `otomo.run` ends when the run is finalized in the same process. After a restart its children still carry the trace ID, but the root span itself is not exported.
  - The run and tool scopes also carry `TraceId`.
  - Tracing and metrics always run in process (with ASP.NET Core and HttpClient instrumentation, `/health` excluded). With `Otomo:Telemetry:OtlpEndpoint` set, it becomes `OTEL_EXPORTER_OTLP_ENDPOINT` (unless that is set) and traces, metrics and logs go to OTLP (`UseOtlpExporter`); logs reach OpenTelemetry through Serilog's provider forwarding.
- **Metrics:** `otomo.runs.active` (gauge: runs with a phase in this process that have not ended), `otomo.runs.duration` (s, by `otomo.run.status`), `otomo.tool.calls` (by `gen_ai.tool.name`, `otomo.tool.status`), `otomo.model.tokens` (meter `Otomo.Models`, by `gen_ai.request.model`, `direction` = `input` / `output` / `cached_input`, `otomo.purpose`), `otomo.model.cost_usd`, `otomo.logs.dropped`. `otomo.sandbox.running` comes with spec 09.
- **Redaction** (`RedactingEnricher`) applies to all sinks, not only the database: properties whose name contains `token`, `secret`, `password`, `apikey`, `api_key` or `api-key` are dropped, also inside destructured objects and dictionaries. Names ending in `Tokens` or `TokenCount` (token counts such as `InputTokens`) are kept.
- **Run trace** (`RunTraceBuilder`, `RunTraceService`, `GET /api/runs/{id}/trace`):
  - The run is read through the workspace filter (another workspace's run is `404 run_not_found`); its steps, tool calls, usage records and input requests are read by its ID, and the durable rows are the run's task (its ID is `Run.DurableTaskId`) and its `otomo.tool` child tasks. The builder itself is a pure function of these rows and the current time.
  - `RunTraceDto` = `run` (the `RunDto` without steps and tool calls), `agentName`, `threadTitle`, `traceId`, `items`, `totals`. Items come in display order: each top-level item is followed by its children (`parentId`, `depth`). Kinds:
    - `Step` (one per `RunStep`, from its start to the end of its last tool call; open while anything in it is open), with a child `ModelCall` (model, tokens, cost, latency = step start to end, finish reason).
    - A step whose model call failed has finish reason `error` (error `model_call_failed`); when the next step uses another model, that step's model call carries `fallbackFromModelId`. A step a crash cut off has finish reason `interrupted`.
    - `ToolCall` (child of its step) from its creation to its end, with `runningAt` (after any approval), `executionMs`, `approvalWaitMs` (sum of its approval requests, up to now while pending), status, arguments, result preview and the restart count of its tool task; a `Failed` call carries the error `tool_failed` with its preview.
    - `InputRequest` (child of its tool call when it has one) with wait time and, for approvals, the `decision`.
    - `ModelCall` items at the top level for usage records of the run that no step stands for (compaction, auto-approval), at the time the record was written (no latency).
    - `Restart` for a task reclaimed after a crash (`count` = its `RestartCount`): the run task's at its first interrupted step (no time if there is none), a tool task's under its tool call.
    - `Error` for the run's error code and message, at its end.
  - Ties in time are ordered restart first, then by step, kind and ID, so the order is stable.
  - Totals: `durationMs` from the run's start (or creation) to its end (or now); `activeMs` is the run task's own `ActiveDuration` (phases and tools without sleeps; spec 06 §4), or, without a task row, model call latencies plus tool execution times; `waitingMs` is the rest. Tokens and cost sum all model call items, so they include compaction and auto-approval calls that `Run`'s own totals leave out.
  - Content: the trace carries only what the run's chat already shows (tool arguments and result previews, model IDs); no prompts or responses. The golden test is `tests/fixtures/observability/run-trace.json` (IDs and times normalized; `OTOMO_UPDATE_GOLDEN=1` rewrites it).
- **Usage** (`UsageReportService`, `GET /api/usage`, `GET /api/usage/summary`):
  - `GET /api/usage?from=&to=&groupBy=&splitBy=` returns `{ from, to, groupBy, splitBy, timeZone, rows }` over `[from, to)`; defaults: `to` = now, `from` = 30 days before `to`, `groupBy` = `day`. The range must be positive and at most 400 days (the retention of usage records), else `400 invalid_range`; an unknown `groupBy` is `400 invalid_group_by`. Spec 23 §5.1 adds `agentId` (only that agent's usage), used by the agent's Activity tab.
  - `splitBy` (optional, an addition for stacked charts) is `agent`, `model` or `purpose` and differs from `groupBy` (else `400 invalid_split`); each row then also has `series` (and `seriesLabel`).
  - Rows: `{ key, label, series, seriesLabel, inputTokens, outputTokens, cachedInputTokens, costUsd, calls }`. Keys: the local date `yyyy-MM-dd` for `day`; the agent ID for `agent` (`none` for usage without an agent, such as knowledge embeddings); the model ID for `model` (all connections together); the purpose name for `purpose`. `label` is the agent's name or the model's display name where known. `costUsd` is the exact sum of micro-USD divided by 10⁶.
  - **Day rule:** a record belongs to the date of its `CreatedAt` in the workspace's time zone (`WorkspaceSettings.TimeZone`; empty or unknown means the server's zone, as for cron triggers, `CronSchedule.WorkspaceZone`); `timeZone` in the response names the zone used. Days are local midnight to local midnight, so a daylight-saving day has 23 or 25 hours. Without a split, every day of the range has a row (zero rows included); with a split, only non-empty combinations.
  - Order: days ascending; other groups by cost, then tokens, descending.
  - EF LINQ only: agent, model and purpose groups are summed by the database (`GroupBy`); for days, which need the zone, the records of the range are streamed (only the needed columns) and summed in memory. The workspace filter scopes every query. The workspace settings are read whole, not by a member of the JSON column (Npgsql would translate that to a PascalCase JSON path that misses the camelCase document).
  - `GET /api/usage/summary`: `{ timeZone, today, last7Days, last30Days, topAgents }`. `today` starts at today's local midnight, `last7Days` at the local midnight six days before, `last30Days` 29 days before; all end now. Each total is `{ from, inputTokens, outputTokens, cachedInputTokens, costUsd, calls }`. `topAgents` are the five agent rows (including `none`) of the last 30 days with the highest cost.
  - Tests run the endpoints on SQLite and on PostgreSQL (skipped without Docker). `Otomo.Server.Tests` starts the PostgreSQL container with the `docker` CLI (`TestDatabase`, same `pgvector/pgvector:pg17` image) instead of Testcontainers: Testcontainers brings Docker.DotNet 4.x, which replaces the sandbox's 3.x in that test project and breaks the Docker sandbox tests.
- **Dashboard `usage` widget** (spec 20): cost of the range as the headline, tokens in/out and calls below, and for `7d` and `30d` a compact column chart of cost per local day; it refreshes every minute and links to `/usage`.
- **Chart colors:** `--chart-1` … `--chart-8` in `layout.css` are the dataviz reference palette in its validated order (light and dark steps), `--chart-other` for the folded-in rest. Series take colors in order by their total; more than the chart's cap fold into "Other". The light steps of slots 2–5 are below 3:1 on the light surface, so charts with them always have a legend and a table view.
- **Diagnostics** (`DiagnosticsService`, `GET /api/diagnostics`): `{ generatedAt, startedAt, uptimeSeconds, versions, dataDir, database, storage, sandboxEngine, sandboxes, scheduler, logging }`.
  - `versions` are the About page's (`AboutService`: server version, commit, API version, runtime, OS, architecture, mode) without the license list.
  - `database` is the provider and, for SQLite, the size of the database file with its `-wal` and `-shm` files. PostgreSQL has no size (`null`): measuring it needs provider-specific SQL (D7).
  - `storage` sums the files under `blobs/`, `logs/` and `backups/`, and the SQLite knowledge file with its index folder (`null` when there is no knowledge file).
  - `sandboxEngine` is `SandboxEngine.Current`, the engine status the monitor refreshes every minute; `sandboxes` counts the workspace's sandboxes by status.
  - `scheduler` comes from `DurableHarness.GetSchedulerStatsAsync` (added here): phases running in this process, the concurrency limit, and durable tasks by status (counted fresh).
  - `logging` is the database sink's dropped-event count and whether OTLP export and content capture are on (flags only, not the endpoint).
  - Uptime counts from when the app was built (`ServerUptime`, on the injected clock).
- **Diagnostics bundle** (`GET /api/diagnostics/bundle`): needs a fresh authentication (D35, `403 reauthentication_required`), like a backup download. It is a zip (`otomo-diagnostics-<yyyyMMdd-HHmmss>.zip`) with:
  - `diagnostics.json`, the diagnostics above;
  - `logs.jsonl`, the log events of the workspace and of no workspace from the last 24 hours, oldest first, at most 50,000 (the newest);
  - `README.txt`.
  - Secrets, as a second line behind the log redaction: every secret value of the workspace (four characters or longer), also in its JSON-escaped form, is replaced by `[redacted]` in every file, and properties named like secrets (the `RedactingEnricher` rule) are dropped again from stored log properties. The test logs and stores events that contain secret values and scans the whole archive for them.
- **Logs API** (`LogQueryService`, `GET /api/logs`):
  - Filters `agentId`, `runId`, `sandboxId`, `level` (the lowest level shown, any case; else `400 invalid_level`), `q` (case-insensitive substring of message or category, at most 200 characters, else `400 invalid_query`), `from`/`to` (on the timestamp; `from` after `to` is `400 invalid_range`), plus `limit` (default 50, at most 200) and `cursor`.
  - Rows are the workspace's events and the server's own (no workspace), newest first by ID (IDs follow the order events were logged in); the cursor is the last ID shown. `log_events` is not a workspace entity, so the workspace condition is written out in the query.
  - Properties named like secrets are dropped again on the way out (rows from before the sink's redaction). Secret values are not scrubbed here, unlike the bundle: that would reveal every secret on each 2-second tail poll, and each reveal is logged and marks the secret used. The `SecretTests` sweep covers `/api/logs`, `/api/usage*`, `/api/diagnostics` and `/api/runs/{id}/trace`.
- **Run list by thread:** `GET /api/agents/{agentId}/runs` also takes `threadId` (an addition for the chat's Trace panel).
- **UI** (OB-07):
  - `/runs/{id}`: header (agent, status, start, link to the thread and to `/logs?runId=`, trace ID), totals (duration, active, waiting with the approval part, tokens, cost, counts), a legend of the bar kinds, and the waterfall: one row per item, indented by depth, a bar on the run's time axis (open items pulse and run to now), restarts and errors as markers; a row expands to its details. Arguments, result previews and messages are rendered as text. The trace is polled every 2 s while the run is open.
  - Chat: the header's Trace button, the thread menu's Trace entry and `/trace` open the Trace panel in the right panel: a picker of the thread's runs (newest first, newest selected) and the compact trace, with a link to the full page (which closes the panel). The thread menu also links to the agent's logs.
  - `/logs` (presets `?runId=`, `?sandboxId=`, `?agentId=`) and `/agents/{id}/logs`: search (debounced), lowest level (default Info), time range (default 24 h), live tail (polls the newest page every 2 s and puts new rows on top), filter chips for run and sandbox. The list is virtualized (`VirtualList`, rows measured as they render, so expanded rows work); scrolling to the end loads older pages; at most 5,000 rows are kept.
  - `/usage`: tiles for today, 7 and 30 days (`/api/usage/summary`); cost or tokens per local day stacked by agent or model for 7, 30 or 90 days, with a table view; tables of agents and models for the period. The tooltip names the series even when there is only one.
  - Settings → Diagnostics: the `/api/diagnostics` facts (refreshed every 10 s) above the durable task list, and "Download diagnostics bundle", which asks for the password when the server wants a fresh authentication.
  - Placeholders of earlier specs removed: the `ComingSoon` component and its milestone strings, the composer's "later" commands, the header's milestone toast.
  - Playwright: `22-observability.e2e.ts` on the scripts `observability` (a tool call, $0.62 of tokens) and `observability-error` (a failing model call); it screenshots the trace, logs, usage and diagnostics pages at 390 px and checks nothing scrolls sideways.

## 10. Tests

- Log redaction and trace builder tests are pure unit tests on fixture rows.

## 11. Open questions / later

- Storing spans locally (e.g. SQLite span store) for a full trace viewer without an external collector.
- Budgets and alerts (daily cost limit → notification / disable agent).
