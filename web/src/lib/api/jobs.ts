import { api, unwrap, type Schemas } from './client.ts';
import { toApiError } from './errors.ts';

// Jobs & automations (spec 16 §5.1, §7). A job's ETag is its concurrency stamp; a webhook URL comes back only in
// the answer that created or rotated its trigger.

export type Job = Schemas['JobDto'];
export type JobRequest = Schemas['JobRequest'];
export type JobTrigger = Schemas['JobTriggerDto'];
export type JobTriggerKind = Schemas['JobTriggerKind'];
export type JobRun = Schemas['JobRunDto'];
export type JobRunStatus = Schemas['JobRunStatus'];
export type JobThreadPolicy = Schemas['JobThreadPolicy'];
export type JobConcurrencyPolicy = Schemas['JobConcurrencyPolicy'];
export type CronPreview = Schemas['CronPreviewDto'];
export type RenderPreview = Schemas['RenderPreviewDto'];

export interface JobWithEtag {
	job: Job;
	etag: string;
}

export const jobQueryKeys = {
	all: ['jobs'] as const,
	list: (archived: boolean, agentId?: string) => ['jobs', 'list', { archived, agentId }] as const,
	detail: (id: string) => ['jobs', id] as const,
	runs: (id: string) => ['jobs', id, 'runs'] as const
};

/** Limits mirrored from the server (JobManagementService). */
export const jobLimits = { maxAttempts: 10, maxTimeoutMinutes: 24 * 60 };

export const threadPolicies: JobThreadPolicy[] = ['NewThreadPerRun', 'FixedThread'];
export const concurrencyPolicies: JobConcurrencyPolicy[] = ['Skip', 'Queue', 'Allow'];

export function isTerminalJobRun(status: JobRunStatus): boolean {
	return status !== 'Queued' && status !== 'Running';
}

function withEtag(result: { data?: unknown; error?: unknown; response: Response }): JobWithEtag {
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { job: result.data as Job, etag: result.response.headers.get('ETag') ?? '' };
}

/** All jobs (pages of 200), optionally of one agent. */
export async function listJobs(
	options: { archived?: boolean; agentId?: string } = {}
): Promise<Job[]> {
	const items: Job[] = [];
	let cursor: string | undefined;
	do {
		const page = await unwrap(
			api.GET('/api/jobs', {
				params: {
					query: {
						archived: options.archived ?? false,
						agentId: options.agentId,
						cursor,
						limit: 200
					}
				}
			})
		);
		items.push(...page.items);
		cursor = page.nextCursor ?? undefined;
	} while (cursor);
	return items;
}

export async function getJob(id: string): Promise<JobWithEtag> {
	return withEtag(await api.GET('/api/jobs/{id}', { params: { path: { id } } }));
}

export async function createJob(body: JobRequest): Promise<JobWithEtag> {
	return withEtag(await api.POST('/api/jobs', { body }));
}

export async function updateJob(id: string, etag: string, body: JobRequest): Promise<JobWithEtag> {
	return withEtag(
		await api.PUT('/api/jobs/{id}', {
			params: { path: { id } },
			headers: { 'If-Match': etag },
			body
		})
	);
}

export async function deleteJob(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/jobs/{id}', { params: { path: { id } } }));
}

export async function setJobEnabled(id: string, enabled: boolean): Promise<void> {
	await unwrap(api.PUT('/api/jobs/{id}/enabled', { params: { path: { id } }, body: { enabled } }));
}

export async function archiveJob(id: string, archive: boolean): Promise<void> {
	await unwrap(
		archive
			? api.POST('/api/jobs/{id}/archive', { params: { path: { id } } })
			: api.POST('/api/jobs/{id}/unarchive', { params: { path: { id } } })
	);
}

export function previewCron(cronExpression: string, timeZone: string | null): Promise<CronPreview> {
	return unwrap(api.POST('/api/jobs/preview-cron', { body: { cronExpression, timeZone } }));
}

/** Renders a draft template (unsaved job) with sample variables. */
export function renderDraft(body: {
	promptTemplate: string;
	jobName: string;
	variables?: Record<string, string>;
	triggerKind?: JobTriggerKind;
}): Promise<RenderPreview> {
	return unwrap(
		api.POST('/api/jobs/render-preview', {
			body: {
				promptTemplate: body.promptTemplate,
				jobName: body.jobName,
				variables: (body.variables ?? null) as Schemas['RenderPreviewRequest']['variables'],
				triggerKind: body.triggerKind ?? 'Manual'
			}
		})
	);
}

export function addTrigger(
	jobId: string,
	body: {
		kind: JobTriggerKind;
		cronExpression?: string | null;
		timeZone?: string | null;
		enabled?: boolean;
	}
): Promise<JobTrigger> {
	return unwrap(
		api.POST('/api/jobs/{id}/triggers', {
			params: { path: { id: jobId } },
			body: { enabled: true, ...body }
		})
	);
}

export function updateTrigger(
	jobId: string,
	triggerId: string,
	body: {
		kind: JobTriggerKind;
		cronExpression?: string | null;
		timeZone?: string | null;
		enabled: boolean;
	}
): Promise<JobTrigger> {
	return unwrap(
		api.PUT('/api/jobs/{id}/triggers/{triggerId}', {
			params: { path: { id: jobId, triggerId } },
			body
		})
	);
}

export async function deleteTrigger(jobId: string, triggerId: string): Promise<void> {
	await unwrap(
		api.DELETE('/api/jobs/{id}/triggers/{triggerId}', {
			params: { path: { id: jobId, triggerId } }
		})
	);
}

/** A new token: the old URL stops working at once. The answer carries the new URL, shown once. */
export function rotateWebhookToken(jobId: string, triggerId: string): Promise<JobTrigger> {
	return unwrap(
		api.POST('/api/jobs/{id}/triggers/{triggerId}/rotate-token', {
			params: { path: { id: jobId, triggerId } }
		})
	);
}

/** Starts a manual run. The request ID makes a repeated click start it once. */
export function runJob(
	id: string,
	requestId: string,
	variables: Record<string, string>
): Promise<Schemas['JobRunStartedDto']> {
	return unwrap(
		api.POST('/api/jobs/{id}/run', {
			params: { path: { id } },
			// JsonObject comes out of the OpenAPI document as an object of nothing.
			body: { requestId, variables: variables as Schemas['RunJobRequest']['variables'] }
		})
	);
}

export async function listJobRuns(
	id: string,
	cursor?: string
): Promise<{ items: JobRun[]; nextCursor: string | null }> {
	const page = await unwrap(
		api.GET('/api/jobs/{id}/runs', { params: { path: { id }, query: { cursor, limit: 50 } } })
	);
	return { items: page.items, nextCursor: page.nextCursor ?? null };
}

export function cancelJobRun(id: string, jobRunId: string): Promise<JobRun> {
	return unwrap(
		api.POST('/api/jobs/{id}/runs/{jobRunId}/cancel', { params: { path: { id, jobRunId } } })
	);
}

/** A curl call that triggers the webhook with a JSON body and a delivery ID. */
export function curlExample(url: string): string {
	return [
		`curl -X POST '${url}' \\`,
		`  -H 'Content-Type: application/json' \\`,
		`  -H 'X-Otomo-Delivery: delivery-1' \\`,
		`  -d '{"event":"test"}'`
	].join('\n');
}

// Cron builder (spec 16 §7): presets map to and from five-field expressions; anything else stays raw.

export type CronPreset =
	| { kind: 'hourly'; minute: number }
	| { kind: 'daily'; hour: number; minute: number }
	| { kind: 'weekdays'; hour: number; minute: number }
	| { kind: 'weekly'; day: number; hour: number; minute: number }
	| { kind: 'custom'; expression: string };

export type CronPresetKind = CronPreset['kind'];

export const cronPresetKinds: CronPresetKind[] = [
	'hourly',
	'daily',
	'weekdays',
	'weekly',
	'custom'
];

export function cronOf(preset: CronPreset): string {
	switch (preset.kind) {
		case 'hourly':
			return `${preset.minute} * * * *`;
		case 'daily':
			return `${preset.minute} ${preset.hour} * * *`;
		case 'weekdays':
			return `${preset.minute} ${preset.hour} * * 1-5`;
		case 'weekly':
			return `${preset.minute} ${preset.hour} * * ${preset.day}`;
		case 'custom':
			return preset.expression.trim();
	}
}

function number(text: string, max: number): number | null {
	if (!/^\d{1,2}$/.test(text)) return null;
	const value = Number(text);
	return value <= max ? value : null;
}

/** The preset an expression stands for, or `custom`. */
export function presetOf(expression: string): CronPreset {
	const fields = expression.trim().split(/\s+/);
	const custom: CronPreset = { kind: 'custom', expression: expression.trim() };
	if (fields.length !== 5) return custom;
	const [m, h, dom, month, dow] = fields;
	const minute = number(m, 59);
	if (minute === null || dom !== '*' || month !== '*') return custom;
	if (h === '*' && dow === '*') return { kind: 'hourly', minute };
	const hour = number(h, 23);
	if (hour === null) return custom;
	if (dow === '*') return { kind: 'daily', hour, minute };
	if (dow === '1-5' || dow === 'MON-FRI') return { kind: 'weekdays', hour, minute };
	const day = number(dow, 7);
	if (day !== null) return { kind: 'weekly', day: day % 7, hour, minute };
	return custom;
}

export function pad2(value: number): string {
	return String(value).padStart(2, '0');
}

/** `08:05` from hour and minute. */
export function clock(hour: number, minute: number): string {
	return `${pad2(hour)}:${pad2(minute)}`;
}

/** Hour and minute from an `<input type="time">` value. */
export function parseClock(value: string): { hour: number; minute: number } | null {
	const match = /^(\d{2}):(\d{2})/.exec(value);
	if (!match) return null;
	const hour = Number(match[1]);
	const minute = Number(match[2]);
	return hour < 24 && minute < 60 ? { hour, minute } : null;
}
