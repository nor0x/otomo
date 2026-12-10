# 16 — Jobs & automations

## 1. Goal & scope

Let agents work without a chat message: on a schedule, when a webhook fires, or on demand with parameters. A job sends a rendered prompt to its agent, in a new thread or a fixed one, and records every run.

**In scope:** `Job`, `JobTrigger`, `JobRun`; cron triggers as durable sleeping tasks; webhook triggers; manual runs with variables; prompt templates; thread policy; concurrency policy; retries and timeouts; job output type override; endpoints and UI.

**Out of scope:** email triggers and chained multi-agent workflows (later; delegation in spec 17 covers agent-to-agent work).

## 2. Depends on

- 02 (`Job`, `JobTrigger`, `JobRun`), 05, 06 (submissions), 07 (sleep/timers), 15 (notifications).

## 3. Concepts

Job, trigger, job run (glossary). A job run creates a submission of type `job.prompt` with `requestId = job:<jobId>:<occurrenceKey>`, so one occurrence can never start twice.

## 4. Data model

`Job`, `JobTrigger`, `JobRun` from spec 02.

**Prompt template** syntax: `{{name}}` placeholders, no logic. Built-in variables: `{{now}}` (ISO, workspace time zone), `{{date}}`, `{{weekday}}`, `{{job.name}}`, `{{trigger.kind}}`, `{{lastRun.at}}`, `{{lastRun.status}}`; manual runs: user-supplied variables; webhooks: `{{payload}}` (the JSON body pretty-printed, max 20,000 characters) and `{{payload.<path>}}` (dot path into the JSON). Unknown variables render as empty and produce a warning in the job editor.

## 5. Contracts

```csharp
public interface IJobService
{
    Task<JobRun> TriggerAsync(Guid jobId, JobTriggerKind kind, string occurrenceKey, JsonObject input, CancellationToken ct);
}
```

Durable tasks:
- `otomo.job.cron` (one per enabled cron trigger), state `{ triggerId, nextFireAt }`.
- `otomo.job.run` (one per job run), state `{ jobRunId, runId?, attempt }`.

### 5.1 Endpoints

| Method & path | Notes |
|---|---|
| `GET /api/jobs` | `?agentId=&enabled=` with next fire time and last run status |
| `POST /api/jobs` · `GET/PUT/DELETE /api/jobs/{id}` | CRUD (If-Match) |
| `PUT /api/jobs/{id}/enabled` | |
| `POST /api/jobs/{id}/triggers` · `PUT/DELETE /api/jobs/{id}/triggers/{triggerId}` | cron (`cronExpression`, `timeZone`), webhook (returns the URL with the token once), manual |
| `POST /api/jobs/{id}/triggers/{triggerId}/rotate-token` | webhook only |
| `POST /api/jobs/{id}/run` | `{ requestId, variables: {} }` → `202 { jobRunId }` (manual) |
| `GET /api/jobs/{id}/runs` | history, paged |
| `POST /api/jobs/{id}/runs/{jobRunId}/cancel` | |
| `POST /api/jobs/preview-cron` | `{ cronExpression, timeZone }` → next 5 occurrences or a validation error |
| `POST /api/jobs/{id}/render-preview` | `{ variables }` → rendered prompt |
| `POST /api/hooks/{jobId}/{token}` | webhook entry point (no user auth; token auth; rate limited); `202 { jobRunId }`; optional header `X-Otomo-Delivery` used as occurrence key for idempotency |

## 6. Behavior

### 6.1 Cron
- Expressions parsed with Cronos (5-field standard, optional seconds disabled), evaluated in the trigger's IANA time zone (DST-correct).
- Enabling a cron trigger starts `otomo.job.cron`: phase `wait` → `Sleep(until = next occurrence)` → phase `fire` → `TriggerAsync(Cron, occurrenceKey = <UTC instant ISO>)` → compute next → `wait`. Disabling or deleting cancels the task.
- **Missed occurrences** (server was down): on wake, if `now − scheduled > 1 hour`, fire once with `trigger.missed = true` and skip older missed ones; otherwise fire normally.
- `NextFireAt` / `LastFiredAt` are projected for the UI.

### 6.2 Webhooks
Token: 32 random bytes, base64url; only its SHA-256 is stored. Requests: max 1 MB body, JSON or form or text (stored as `payload` string), rate limit 60/minute per job. Disabled jobs or triggers → `404` (do not reveal existence).

### 6.3 `TriggerAsync`
1. Reject if the job or agent is disabled/archived → record `JobRun(Skipped)`.
2. Insert `JobRun(Queued)` with unique `(JobId, OccurrenceKey)` → duplicate returns the existing run.
3. Concurrency policy, if a run of this job is active: `Skip` → `Skipped`; `Queue` → stays `Queued` and starts when the active one ends; `Allow` → proceed.
4. Start `otomo.job.run`.

### 6.4 `otomo.job.run`
- **`submit`**: render the prompt; choose the thread (`NewThreadPerRun`: create thread `Origin = Job`, title `<job name> · <date>`; `FixedThread`: the configured thread); submit `job.prompt` with `requestId = job:<jobId>:<occurrenceKey>:<attempt>` and the job's output type override (passed in the submission payload; the run uses it instead of the agent's); project `JobRun(Running, ThreadId, RunId)`; → `WaitForChildren(run)` (the run task is started as a child of the job run task via the router).
- **`complete`**: run `Completed` → `Succeeded`; `Failed`/`Interrupted` → retry if `attempt < MaxAttempts` (backoff 1 min × attempt), else `Failed` + `JobFailed` notification; `Cancelled` → `Cancelled`.
- **Timeout**: the job run sleeps with `until = start + TimeoutMinutes` alongside the child wait; on timeout it cancels the run → `Failed(timeout)`.

## 7. UI

- **Jobs** page: table of jobs (agent, triggers summary like "Weekdays 08:00 Europe/Berlin", next run, last run status, enabled toggle), "New job".
- **Job editor**: agent picker, name, prompt template editor with variable chips and live preview, thread policy, output type override, concurrency, retries, timeout; triggers list: cron builder (presets: hourly, daily at, weekdays at, weekly; or raw expression with next-5 preview and time zone), webhook (URL shown once with copy button, rotate, curl example), manual.
- **Run now** dialog with variables form (from `{{variables}}` found in the template).
- **Run history**: status, trigger, start/end, duration, cost, link to the thread/run.
- Agent page shows its jobs.

## 8. Configuration & security

- Webhook URLs contain bearer-equivalent tokens; shown once, rotatable.
- Webhook payloads are untrusted input rendered into prompts (D16); the template wraps `{{payload}}` in a `<webhook_payload>` block automatically.
- `Otomo:Jobs:MissedFireWindowMinutes` (default 60).

## 9. Tasks

| ID | Task | Acceptance criteria |
|---|---|---|
| JB-01 | Job/trigger CRUD endpoints, validation, cron preview, render preview | Integration tests |
| JB-02 | Template renderer with built-in variables and JSON dot paths | Unit tests |
| JB-03 | `IJobService.TriggerAsync` with idempotency and concurrency policies | Tests for Skip/Queue/Allow and duplicate occurrence keys |
| JB-04 | `otomo.job.cron` task incl. DST and missed-occurrence handling | `FakeTimeProvider` tests across a DST change |
| JB-05 | `otomo.job.run` task: thread policy, output override, retries, timeout | Tests with `FakeChatClient` |
| JB-06 | Webhook endpoint with token auth, limits, delivery-ID idempotency | Integration tests |
| JB-07 | UI: jobs list, editor, cron builder, webhook panel, run now, history | Playwright: create a daily job, run now, see the thread |

## 10. Tests

- Time-based tests use `FakeTimeProvider` and the in-memory durable storage.
- One SQLite test proves a cron task survives a restart and fires at the right time.

## 11. Open questions / later

- Email triggers (IMAP polling or inbound webhook from a mail service).
- Event triggers from other jobs/agents ("when job A succeeds, run job B").
- Calendar-style view of upcoming job runs.
