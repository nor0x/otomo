import { api, unwrap, type Schemas } from './client.ts';
import { toApiError } from './errors.ts';

// Input requests (questions and approvals), notifications and notification settings (spec 15 §4, §5.2).

export type InputRequest = Schemas['InputRequestDto'];
export type InputRequestKind = Schemas['InputRequestKind'];
export type InputRequestStatus = Schemas['InputRequestStatus'];
export type Notification = Schemas['NotificationDto'];
export type NotificationKind = Schemas['NotificationKind'];
export type NotificationPage = Schemas['NotificationPageDto'];
export type NotificationSettings = Schemas['NotificationSettingsDto'];
export type NotificationChannel = Schemas['NotificationChannelDto'];
export type NotificationChannelKind = Schemas['NotificationChannelKind'];
export type NotificationChannelInput = Schemas['NotificationChannelInput'];
export type ChannelResult = Schemas['ChannelResult'];

export interface QuestionOption {
	id: string;
	label: string;
	description?: string | null;
}

/** A question from `ask_user`, an MCP server or `otomo ask` (spec 15 §4). */
export interface QuestionPayload {
	kind: 'Question';
	prompt: string;
	options?: QuestionOption[] | null;
	multiSelect: boolean;
	allowFreeText: boolean;
	/** A JSON Schema object: the answer is a form. */
	schema?: JsonSchema | null;
	timeoutMinutes?: number | null;
	source: string;
	/** An OpenUI program shown with the question (spec 27 §5.5); its `@ToAssistant` answers it. */
	ui?: { program: string; libraryVersion: number } | null;
}

/** A before/after view of the document a call changes; `kind` names it (`layout`). */
export interface ApprovalPreview {
	kind: string;
	before: unknown;
	after: unknown;
}

/** A tool call that waits for approval; `arguments` are exactly what runs. */
export interface ApprovalPayload {
	kind: 'Approval';
	toolName: string;
	toolSource: string;
	arguments: unknown;
	approvalKey?: string | null;
	risk: 'ReadOnly' | 'Write' | 'External' | 'Destructive';
	reason: string;
	/** The tool's own sentence on what the call does, e.g. which agents it involves (spec 17). */
	summary?: string | null;
	/** The document before and after the call, from tools that change one (e.g. `update_layout`, spec 20, D34). */
	preview?: ApprovalPreview | null;
	rememberPatterns: string[];
	/** Session secrets a `shell` command references (spec 30); names only. */
	sessionSecrets?: string[];
	/** The agent's secret variables the command uses (spec 32 §6.3): names only. */
	agentSecrets?: string[];
}

/** A request for a session secret (spec 30 §5.2); the value is answered through `POST …/secret`, never `/answer`. */
export interface SecretPayload {
	kind: 'Secret';
	name: string;
	/** The agent's words (markdown); untrusted. */
	reason: string;
	allowedHosts: string[];
	ttlMinutes: number;
	/** The thread already has a secret with this name, which the answer replaces. */
	replaces: boolean;
	/** The agent has a secret variable with this name, which the answer overrides in this conversation (spec 32 §6.4). */
	overridesAgentSecret?: boolean;
	/** The card may offer "Keep for this agent" (spec 32 §6.7). */
	canKeepForAgent?: boolean;
	source: string;
}

/** How a secret request was answered; never the value. */
export interface SecretResponse {
	provided: boolean;
	expiresAt?: string | null;
	/** The agent the value was also kept for as a secret variable (spec 32 §6.7). */
	keptForAgent?: string | null;
	/** Keeping was asked for and failed: provided for this conversation only. */
	notKept?: boolean;
}

export interface QuestionResponse {
	selectedOptionIds?: string[];
	text?: string;
	formValues?: Record<string, unknown>;
	/** The answer from the question's UI: what its `@ToAssistant` sent (spec 27 §5.5). */
	ui?: {
		label: string;
		message: string;
		formName?: string | null;
		formState?: unknown;
		context?: unknown;
	};
}

export type ApprovalRemember = 'once' | 'thread' | 'always';

export interface ApprovalResponse {
	decision: 'approve' | 'reject';
	note?: string;
	remember?: ApprovalRemember;
}

/** The subset of JSON Schema the form renderer understands (spec 15 §7). */
export interface JsonSchema {
	type?: string | string[];
	title?: string;
	description?: string;
	format?: string;
	enum?: unknown[];
	default?: unknown;
	minimum?: number;
	maximum?: number;
	minLength?: number;
	maxLength?: number;
	properties?: Record<string, JsonSchema>;
	required?: string[];
}

/** `inputRequest.created` / `inputRequest.resolved` on the workspace and thread topics. */
export interface InputRequestEvent {
	id: string;
	agentId: string;
	threadId: string;
	runId: string;
	status: InputRequestStatus;
}

export const inputQueryKeys = {
	all: ['input-requests'] as const,
	list: (status: string, agentId?: string) => ['input-requests', status, agentId ?? 'all'] as const,
	count: ['input-requests', 'count'] as const,
	notifications: ['notifications'] as const,
	settings: ['notification-settings'] as const
};

export function listInputRequests(query: {
	status?: InputRequestStatus;
	agentId?: string;
	threadId?: string;
	cursor?: string;
	limit?: number;
}): Promise<Schemas['CursorPageOfInputRequestDto']> {
	return unwrap(api.GET('/api/input-requests', { params: { query } }));
}

export async function pendingCount(): Promise<number> {
	return (await unwrap(api.GET('/api/input-requests/count'))).pending;
}

export function getInputRequest(id: string): Promise<InputRequest> {
	return unwrap(api.GET('/api/input-requests/{id}', { params: { path: { id } } }));
}

export function answerInputRequest(
	id: string,
	response: QuestionResponse | ApprovalResponse
): Promise<InputRequest> {
	return unwrap(
		api.POST('/api/input-requests/{id}/answer', {
			params: { path: { id } },
			body: { response }
		})
	);
}

export function cancelInputRequest(id: string): Promise<InputRequest> {
	return unwrap(api.POST('/api/input-requests/{id}/cancel', { params: { path: { id } } }));
}

// ── Notifications ────────────────────────────────────────────────────────────────────────────

export function listNotifications(query: {
	unread?: boolean;
	cursor?: string;
	limit?: number;
}): Promise<NotificationPage> {
	return unwrap(api.GET('/api/notifications', { params: { query } }));
}

export async function markNotificationRead(id: string): Promise<void> {
	await unwrap(api.POST('/api/notifications/{id}/read', { params: { path: { id } } }));
}

export async function markAllNotificationsRead(): Promise<void> {
	await unwrap(api.POST('/api/notifications/read-all'));
}

export async function getNotificationSettings(): Promise<{
	settings: NotificationSettings;
	etag: string;
}> {
	const result = await api.GET('/api/notification-settings');
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { settings: result.data, etag: result.response.headers.get('ETag') ?? '' };
}

export async function saveNotificationSettings(
	etag: string,
	body: Schemas['SaveNotificationSettings']
): Promise<{ settings: NotificationSettings; etag: string }> {
	const result = await api.PUT('/api/notification-settings', {
		headers: { 'If-Match': etag },
		body
	});
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { settings: result.data, etag: result.response.headers.get('ETag') ?? '' };
}

export async function testNotifications(): Promise<ChannelResult[]> {
	return (await unwrap(api.POST('/api/notification-settings/test'))).results;
}

export async function vapidPublicKey(): Promise<string> {
	return (await unwrap(api.GET('/api/push/vapid-public-key'))).publicKey;
}

/** Registers this browser's push subscription with the server; returns the subscription's ID. */
export async function registerPushSubscription(
	subscription: PushSubscriptionJSON
): Promise<string> {
	const keys = subscription.keys ?? {};
	const created = await unwrap(
		api.POST('/api/push-subscriptions', {
			body: {
				endpoint: subscription.endpoint ?? '',
				keys: { p256dh: keys.p256dh ?? '', auth: keys.auth ?? '' },
				deviceId: null
			}
		})
	);
	return created.id;
}

export async function deletePushSubscription(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/push-subscriptions/{id}', { params: { path: { id } } }));
}

/** The notification kinds that have a per-event toggle (spec 15 §6.5). */
export const notificationKinds: NotificationKind[] = [
	'InputRequested',
	'RunFailed',
	'RunCompleted',
	'GuestReplied',
	'JobFailed',
	'SandboxFailed',
	'CliLimit',
	'CliUpdate',
	'System'
];

// ── Helpers for the cards ────────────────────────────────────────────────────────────────────

/** A one-line summary of an answered request, for collapsed cards and the inbox. */
export function summarizeResponse(
	payload: QuestionPayload | ApprovalPayload,
	response: unknown,
	answeredBy: 'User' | 'Timeout' | 'Cancelled'
): { key: SummaryKey; values?: Record<string, string> } {
	if (answeredBy === 'Cancelled') return { key: 'input.summary.dismissed' };
	const r = (response ?? {}) as Record<string, unknown>;
	if (payload.kind === 'Approval') {
		if (answeredBy === 'Timeout') return { key: 'input.summary.expired' };
		if (r.decision !== 'approve')
			return typeof r.note === 'string' && r.note
				? { key: 'input.summary.rejectedWithNote', values: { note: r.note } }
				: { key: 'input.summary.rejected' };
		return r.remember === 'thread'
			? { key: 'input.summary.approvedThread' }
			: r.remember === 'always'
				? { key: 'input.summary.approvedAlways' }
				: { key: 'input.summary.approved' };
	}
	if (r.timedOut === true && answeredBy === 'Timeout') return { key: 'input.summary.timedOut' };
	const selected = Array.isArray(r.selectedOptionIds) ? (r.selectedOptionIds as string[]) : [];
	const labels = selected.map((id) => payload.options?.find((o) => o.id === id)?.label ?? id);
	const parts = [...labels];
	if (typeof r.text === 'string' && r.text) parts.push(r.text);
	if (r.formValues && typeof r.formValues === 'object')
		parts.push(
			Object.entries(r.formValues as Record<string, unknown>)
				.map(([k, v]) => `${k}: ${typeof v === 'string' ? v : JSON.stringify(v)}`)
				.join(', ')
		);
	if (r.ui && typeof r.ui === 'object') {
		const ui = r.ui as { label?: unknown; formName?: unknown };
		if (typeof ui.label === 'string') parts.push(ui.label);
	}
	const answer = parts.join(' · ');
	return answeredBy === 'Timeout'
		? { key: 'input.summary.defaulted', values: { answer } }
		: { key: 'input.summary.answered', values: { answer } };
}

export type SummaryKey =
	| 'input.summary.dismissed'
	| 'input.summary.expired'
	| 'input.summary.rejected'
	| 'input.summary.rejectedWithNote'
	| 'input.summary.approved'
	| 'input.summary.approvedThread'
	| 'input.summary.approvedAlways'
	| 'input.summary.timedOut'
	| 'input.summary.defaulted'
	| 'input.summary.answered';

/** An `edit_file` call as removed and added lines (spec 15 §7: diffs for edit_file); null for other shapes. */
export function editDiff(args: unknown): { removed: string[]; added: string[] } | null {
	if (!args || typeof args !== 'object') return null;
	const a = args as Record<string, unknown>;
	if (typeof a.oldText !== 'string') return null;
	return {
		removed: a.oldText.split('\n'),
		added: typeof a.newText === 'string' ? a.newText.split('\n') : []
	};
}

/** Initial form values from the schema's defaults. */
export function formDefaults(schema: JsonSchema): Record<string, unknown> {
	const values: Record<string, unknown> = {};
	for (const [name, field] of Object.entries(schema.properties ?? {})) {
		if (typeOf(field) === 'object') values[name] = formDefaults(field);
		else if (field.default !== undefined) values[name] = field.default;
		else if (typeOf(field) === 'boolean') values[name] = false;
	}
	return values;
}

/** The first non-null type of a field. */
export function typeOf(field: JsonSchema): string {
	const type = Array.isArray(field.type) ? field.type.find((t) => t !== 'null') : field.type;
	return type ?? (field.enum ? 'string' : field.properties ? 'object' : 'string');
}

/** Names of required fields that are empty, with nested paths as `parent.child`. */
export function missingRequired(
	schema: JsonSchema,
	values: Record<string, unknown>,
	prefix = ''
): string[] {
	const missing: string[] = [];
	for (const [name, field] of Object.entries(schema.properties ?? {})) {
		const value = values[name];
		if (typeOf(field) === 'object') {
			missing.push(
				...missingRequired(field, (value as Record<string, unknown>) ?? {}, `${prefix}${name}.`)
			);
		} else if (
			schema.required?.includes(name) &&
			(value === undefined || value === null || value === '')
		) {
			missing.push(prefix + name);
		}
	}
	return missing;
}

/** Drops empty optional values so the server validates only what was filled in. */
export function cleanForm(values: Record<string, unknown>): Record<string, unknown> {
	const out: Record<string, unknown> = {};
	for (const [name, value] of Object.entries(values)) {
		if (value === undefined || value === null || value === '') continue;
		out[name] =
			value && typeof value === 'object' && !Array.isArray(value)
				? cleanForm(value as Record<string, unknown>)
				: value;
	}
	return out;
}
