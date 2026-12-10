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
| OB-01 | Serilog setup, file/console sinks, scopes, redaction | Logs carry `AgentId`/`RunId` inside runs; redaction test |
| OB-02 | `DatabaseLogSink` with batching and retention job | 10,000 log events/s do not block request threads (bounded channel, drop-oldest with a counter) |
| OB-03 | OpenTelemetry wiring, activity sources, meters, OTLP export option, `Run.TraceId` | Spans visible with an in-memory exporter; trace ID stored on the run |
| OB-04 | `GET /api/runs/{id}/trace` builder | Golden test from a scripted run with tools, approval and fallback |
| OB-05 | Usage endpoints | Aggregation tests on SQLite and PostgreSQL |
| OB-06 | Diagnostics endpoint + bundle | Bundle contains no secret values (test) |
| OB-07 | UI: run trace, logs, usage, diagnostics | Playwright on fixture data |

## 10. Tests

- Log redaction and trace builder tests are pure unit tests on fixture rows.

## 11. Open questions / later

- Storing spans locally (e.g. SQLite span store) for a full trace viewer without an external collector.
- Budgets and alerts (daily cost limit → notification / disable agent).
