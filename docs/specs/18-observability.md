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
| OB-04 | `GET /api/runs/{id}/trace` builder | Golden test from a scripted run with tools, approval and fallback |
| OB-05 | Usage endpoints | Aggregation tests on SQLite and PostgreSQL |
| OB-06 | Diagnostics endpoint + bundle | Bundle contains no secret values (test) |
| OB-07 | UI: run trace, logs, usage, diagnostics; also wires the dashboard's `usage` widget (spec 20 §9.1: `web/src/lib/components/home/widgets/usage-widget.svelte` shows "available with spec 18" until then) | Playwright on fixture data |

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

## 10. Tests

- Log redaction and trace builder tests are pure unit tests on fixture rows.

## 11. Open questions / later

- Storing spans locally (e.g. SQLite span store) for a full trace viewer without an external collector.
- Budgets and alerts (daily cost limit → notification / disable agent).
