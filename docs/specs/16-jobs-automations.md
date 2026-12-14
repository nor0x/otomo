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
| JB-01 ✅ | Job/trigger CRUD endpoints, validation, cron preview, render preview | Integration tests |
| JB-02 ✅ | Template renderer with built-in variables and JSON dot paths | Unit tests |
| JB-03 ✅ | `IJobService.TriggerAsync` with idempotency and concurrency policies | Tests for Skip/Queue/Allow and duplicate occurrence keys |
| JB-04 ✅ | `otomo.job.cron` task incl. DST and missed-occurrence handling | `FakeTimeProvider` tests across a DST change |
| JB-05 ✅ | `otomo.job.run` task: thread policy, output override, retries, timeout | Tests with `FakeChatClient` |
| JB-06 ✅ | Webhook endpoint with token auth, limits, delivery-ID idempotency | Integration tests |
| JB-07 ✅ | UI: jobs list, editor, cron builder, webhook panel, run now, history | Playwright: create a daily job, run now, see the thread |

### 9.1 Implementation notes

Clarifications made while implementing spec 16. None changes the behavior above unless it names a decision.

- **Run link (D26).** A job run's run is started through `ThreadSubmissionRouter` with `ParentTaskId` = the job run task, so it is a child task and `durable.child` wakes the job run. When the run is queued behind the thread's active run (fixed thread), it has no task yet; cancelling a queued run signals the job run with `otomo.run.ended` (key = run id). The job's output type override travels in the submission (`OutputTypeId`) into the run state and the tool state (`RunTaskDefinition.EffectiveConfig`); `Run.JobRunId` links the run to its job run, and artifact auto-publish uses the override too.
- **Request ID (D27).** `requestId = job:<jobRunId N>:<attempt>`, not `job:<jobId>:<occurrenceKey>:<attempt>`: the occurrence key may be up to 200 characters (`webhook:<delivery>`), the job run ID is already unique per occurrence.
- **Occurrence keys.** Cron: the scheduled UTC instant (`yyyy-MM-ddTHH:mm:ssZ`); manual: `manual:<requestId>`; webhook: `webhook:<X-Otomo-Delivery>` (at most 190 characters, else `400 invalid_delivery_id`), or `webhook:<new id>` without the header. Keys are 1–200 characters.
- **Job slots (D28).** `TriggerAsync` reads and writes the job's `job.slots` state doc (running and waiting job run IDs) with its version in the same commit as the job run, so two triggers of one job never decide on the same state. The doc is read before the duplicate check: a parallel trigger of the same occurrence then fails with a version conflict and finds the existing job run on the next round, and the unique `(JobId, OccurrenceKey)` index stays a backstop. Stale entries (ended tasks, job runs no longer queued) are dropped on every read. A queued job run (`Queue`) has no task until the active one ends and starts it.
- **Skipped runs.** A disabled or archived job or a disabled or archived agent records `JobRun(Skipped)` with the reason as `ErrorMessage`; `Skip` while busy records "Another run of this job was still active.". The task checks job and agent again when it starts (a queued run whose job was disabled meanwhile is skipped).
- **Retries** reuse the attempt's thread (a new-thread-per-run job keeps one thread per occurrence). The timeout counts per attempt from its start; a timed-out attempt cancels its run and fails the job run without a retry. `JobFailed` is sent once, when the job run fails for good; the run's own `RunFailed` notifications (spec 15) are unchanged.
- **Thread title** is `<job name> · <yyyy-MM-dd>` in the workspace time zone.
- **Cron tasks.** Disabling or archiving a job ends its cron tasks like disabling a trigger; enabling starts new ones. A cron task ends by itself when its trigger is no longer its own (`DurableTaskId` points to another task), so a replaced task never fires twice. A changed workspace time zone takes effect when a trigger is next saved (spec 20 owns workspace settings).
- **Missed occurrences** fire once at the latest scheduled instant before now, with `trigger.missed = true` (shown as "fired late" in the history).
- **Webhooks (D29).** The entry point uses the request's workspace context; triggers and job runs are found only through the job, never with `IgnoreQueryFilters()`. Every enabled webhook trigger of an enabled, unarchived job is compared by SHA-256 in constant time; wrong tokens, unknown, disabled or archived jobs and triggers, and other workspaces' jobs all answer the same `404 not_found`. The body is read with a 1 MB cap (`413 payload_too_large`, also when the host does not enforce the limit); JSON (`application/json`, `+json`) is kept as JSON (`400 invalid_payload` when invalid), form bodies (urlencoded or multipart, files ignored) become an object whose repeated fields are arrays, anything else a string. The rate limit (`429 rate_limited`) is a fixed window of 60 per minute per job ID, counted before the token check. The payload is stored in `JobRun.Input` and rendered with `{{payload}}`; the first delivery of a delivery ID wins. The webhook URL uses `Otomo:PublicBaseUrl` when set, else the request's origin.
- **No token in logs or traces.** The exception handler logs the path with the token replaced by `***`, the Serilog enricher redacts `/api/hooks/<jobId>/<token>` in every string property, and the ASP.NET Core span gets the redacted `url.path` and name.
- **Payload rendering.** `{{payload}}` is the whole body as indented JSON (or the text) in `<webhook_payload>…</webhook_payload>`; `{{payload.a.b}}` is the value at that path in `<webhook_payload path="a.b">`. A `</webhook_payload` inside the payload is written as `<\/webhook_payload` so it cannot close the block. Each block is cut at 20,000 characters with `[truncated: N more characters]`.
- **Extra endpoints.** `POST /api/jobs/{id}/archive` and `…/unarchive`; `POST /api/jobs/render-preview` (draft template and name, for the editor before the job is saved); `GET /api/jobs/{id}/runs/{jobRunId}`; `GET /api/jobs` also takes `archived`. `POST /api/jobs/{id}/run` works without a manual trigger (a disabled job records a skipped run); with an enabled manual trigger the job run carries its ID. The run endpoints answer `JobRunDto` with the summed cost of all attempts.
- **Manual "Run now"** asks for the placeholders that are not built-ins (`runVariables` of the job); the dialog creates one request ID per opening.
- **`IJobService`** also has `TriggerAsync(JobOccurrence)` (with the trigger ID) and `CancelAsync(jobId, jobRunId)`. Task states carry more than §5 lists (job ID, thread ID, agent ID, attempt start, outcome).
- **UI.** The agent editor has a "Jobs" section listing the agent's jobs with a "New job" link (the agent page itself opens the latest thread). The cron builder's time zone field left empty means the workspace's zone; the preview names the zone it used.

## 10. Tests

- Time-based tests use `FakeTimeProvider` and the in-memory durable storage.
- One SQLite test proves a cron task survives a restart and fires at the right time.

## 11. Open questions / later

- Email triggers (IMAP polling or inbound webhook from a mail service).
- Event triggers from other jobs/agents ("when job A succeeds, run job B").
- Calendar-style view of upcoming job runs.
