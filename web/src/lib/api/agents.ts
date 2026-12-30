import { api, getConnection, unwrap, type Schemas } from './client.ts';
import { readApiError, toApiError } from './errors.ts';

// Agents, versions, packages and templates (spec 05 §5.1).

/** `T` with every optional property present; the server always sends full configs. */
export type Complete<T> = T extends (infer U)[]
	? Complete<U>[]
	: T extends object
		? { [K in keyof T]-?: Complete<T[K]> }
		: T;

export type AgentConfig = Complete<Schemas['AgentConfig']>;
export type Agent = Omit<Schemas['AgentDto'], 'currentVersion'> & {
	currentVersion: Omit<Schemas['AgentVersionDto'], 'config'> & { config: AgentConfig };
};
export type AgentSummary = Schemas['AgentSummaryDto'];
export type AgentAppearance = Complete<Schemas['AgentAppearance']>;

/** The appearance with defaults for fields the server may leave out. */
export function fullAppearance(a: Schemas['AgentAppearance']): AgentAppearance {
	return {
		emoji: a.emoji ?? '🤖',
		color: a.color ?? '#6366f1',
		avatarSeed: a.avatarSeed ?? null,
		avatarBlobHash: a.avatarBlobHash ?? null
	};
}
export type AgentVersionSummary = Schemas['AgentVersionSummaryDto'];
export type AgentTemplate = Schemas['AgentTemplateDto'];
export type ConfigIssue = Schemas['AgentConfigIssue'];
export type ValidationResult = Schemas['AgentValidationResult'];
export type ModelRef = Schemas['ModelRef'];
export type ReasoningEffort = Schemas['ReasoningEffort'];
export type Features = Schemas['FeaturesDto'];

export const queryKeys = {
	agents: (archived = false) => ['agents', { archived }] as const,
	agent: (id: string) => ['agent', id] as const,
	versions: (id: string) => ['agent', id, 'versions'] as const,
	profile: (id: string) => ['agent', id, 'profile'] as const,
	version: (id: string, number: number) => ['agent', id, 'versions', number] as const,
	templates: ['agent-templates'] as const
};

export const reasoningEfforts: ReasoningEffort[] = ['Default', 'None', 'Low', 'Medium', 'High'];

// Built-in tools the editor can switch on (spec 06 §5.4). ask_user is always on.

export type ToolGroup = 'conversation' | 'web' | 'output' | 'files' | 'shell';

export type BuiltinToolName =
	| 'ask_user'
	| 'update_plan'
	| 'wait'
	| 'web_fetch'
	| 'publish_artifact'
	| 'request_secret'
	| 'read_file'
	| 'write_file'
	| 'edit_file'
	| 'list_files'
	| 'search_files'
	| 'shell';

export interface BuiltinTool {
	name: BuiltinToolName;
	group: ToolGroup;
	needsSandbox: boolean;
	locked?: boolean;
}

export const builtinTools: BuiltinTool[] = [
	{ name: 'ask_user', group: 'conversation', needsSandbox: false, locked: true },
	{ name: 'update_plan', group: 'conversation', needsSandbox: false },
	{ name: 'wait', group: 'conversation', needsSandbox: false },
	{ name: 'web_fetch', group: 'web', needsSandbox: false },
	{ name: 'publish_artifact', group: 'output', needsSandbox: false },
	{ name: 'request_secret', group: 'conversation', needsSandbox: false },
	{ name: 'read_file', group: 'files', needsSandbox: true },
	{ name: 'write_file', group: 'files', needsSandbox: true },
	{ name: 'edit_file', group: 'files', needsSandbox: true },
	{ name: 'list_files', group: 'files', needsSandbox: true },
	{ name: 'search_files', group: 'files', needsSandbox: true },
	{ name: 'shell', group: 'shell', needsSandbox: true }
];

/** The enabled list with `name` switched on or off: catalog order first, unknown names kept at the end. */
export function toggleTool(enabled: string[], name: string, on: boolean): string[] {
	const rest = enabled.filter((n) => n !== name);
	if (on) rest.push(name);
	const known: string[] = builtinTools.map((tool) => tool.name).filter((n) => rest.includes(n));
	return known.concat(rest.filter((n) => !known.includes(n)));
}

/**
 * The enabled list with every sandbox tool (shell and file tools) switched on: what the editor does when the user
 * turns the sandbox on, so the agent can use it (spec 06 §5.4).
 */
export function withSandboxTools(enabled: string[]): string[] {
	return builtinTools
		.filter((tool) => tool.needsSandbox)
		.reduce((list, tool) => toggleTool(list, tool.name, true), enabled);
}

export const toolGroups: ToolGroup[] = ['conversation', 'web', 'output', 'files', 'shell'];

// Editor sections (spec 05 §7) and the feature each one needs from /api/meta.

export type SectionId =
	| 'general'
	| 'instructions'
	| 'model'
	| 'harness'
	| 'tools'
	| 'skills'
	| 'mcp'
	| 'knowledge'
	| 'output'
	| 'sandbox'
	| 'delegation'
	| 'limits'
	| 'jobs'
	| 'history';

export const sections: { id: SectionId; feature?: keyof Features }[] = [
	{ id: 'general' },
	{ id: 'instructions' },
	{ id: 'model' },
	{ id: 'harness', feature: 'externalCli' },
	{ id: 'tools' },
	{ id: 'skills', feature: 'skills' },
	{ id: 'mcp', feature: 'mcp' },
	{ id: 'knowledge', feature: 'knowledge' },
	{ id: 'output', feature: 'outputTypes' },
	{ id: 'sandbox', feature: 'sandbox' },
	{ id: 'delegation', feature: 'delegation' },
	{ id: 'limits' },
	{ id: 'jobs' },
	{ id: 'history' }
];

/** Sections whose backing spec is done (feature `available`), in editor order. */
export function visibleSections(features: Features | null | undefined): SectionId[] {
	return sections
		.filter((s) => !s.feature || features?.[s.feature] === 'available')
		.map((s) => s.id);
}

/** The editor section a validation field belongs to, e.g. `model.fallbacks[0]` → `model`. */
export function sectionOf(field: string): SectionId {
	const root = field.split(/[.[]/)[0];
	switch (root) {
		case 'instructions':
		case 'variables':
			return 'instructions';
		case 'model':
			return 'model';
		case 'harness':
			return 'harness';
		case 'tools':
		case 'approval':
			return 'tools';
		case 'skillIds':
			return 'skills';
		case 'mcpServers':
			return 'mcp';
		case 'knowledge':
			return 'knowledge';
		case 'outputTypeId':
			return 'output';
		case 'sandbox':
		case 'browser':
			return 'sandbox';
		case 'delegation':
		case 'workspaceControl':
			return 'delegation';
		case 'limits':
		case 'context':
			return 'limits';
		default:
			return 'general';
	}
}

/** Issues whose field is `prefix` or below it. */
export function issuesFor(issues: ConfigIssue[], prefix: string): ConfigIssue[] {
	return issues.filter(
		(i) =>
			i.field === prefix || i.field.startsWith(`${prefix}.`) || i.field.startsWith(`${prefix}[`)
	);
}

/** `{{name}}` placeholders: built-ins first, then the agent's own variables. */
export function variableNames(variables: Record<string, string>): string[] {
	return ['date', 'agent.name', ...Object.keys(variables)];
}

/** The instructions as the model would see them, for the editor preview. Unknown placeholders stay as they are. */
export function renderInstructions(
	instructions: string,
	variables: Record<string, string>,
	agentName: string,
	now: Date = new Date()
): string {
	const values: Record<string, string> = {
		...variables,
		date: now.toISOString().slice(0, 10),
		'agent.name': agentName
	};
	return instructions.replace(/\{\{\s*([\w.]+)\s*\}\}/g, (match, name: string) =>
		name in values ? values[name] : match
	);
}

export function isValidSlug(slug: string): boolean {
	return /^[a-z0-9-]{2,64}$/.test(slug);
}

export function sameJson(a: unknown, b: unknown): boolean {
	return JSON.stringify(a) === JSON.stringify(b);
}

export function cloneConfig(config: AgentConfig): AgentConfig {
	return structuredClone(config);
}

// Side-by-side line diff for the history section.

export type DiffKind = 'same' | 'removed' | 'added' | 'changed';

export interface DiffRow {
	kind: DiffKind;
	left: string | null;
	right: string | null;
}

/** Aligns two texts line by line (LCS); runs of removed and added lines are paired as `changed`. */
export function diffLines(before: string, after: string): DiffRow[] {
	const a = before.split('\n');
	const b = after.split('\n');
	const lcs: number[][] = Array.from({ length: a.length + 1 }, () =>
		new Array<number>(b.length + 1).fill(0)
	);
	for (let i = a.length - 1; i >= 0; i--) {
		for (let j = b.length - 1; j >= 0; j--) {
			lcs[i][j] = a[i] === b[j] ? lcs[i + 1][j + 1] + 1 : Math.max(lcs[i + 1][j], lcs[i][j + 1]);
		}
	}
	const rows: DiffRow[] = [];
	let removed: string[] = [];
	let added: string[] = [];
	const flush = () => {
		const n = Math.max(removed.length, added.length);
		for (let k = 0; k < n; k++) {
			const left = removed[k] ?? null;
			const right = added[k] ?? null;
			rows.push({
				kind: left !== null && right !== null ? 'changed' : left !== null ? 'removed' : 'added',
				left,
				right
			});
		}
		removed = [];
		added = [];
	};
	let i = 0;
	let j = 0;
	while (i < a.length || j < b.length) {
		if (i < a.length && j < b.length && a[i] === b[j]) {
			flush();
			rows.push({ kind: 'same', left: a[i], right: b[j] });
			i++;
			j++;
		} else if (j < b.length && (i >= a.length || lcs[i][j + 1] >= lcs[i + 1][j])) {
			added.push(b[j++]);
		} else {
			removed.push(a[i++]);
		}
	}
	flush();
	return rows;
}

// API calls

export async function listAgents(archived = false): Promise<AgentSummary[]> {
	const items: AgentSummary[] = [];
	let cursor: string | undefined;
	do {
		const page = await unwrap(
			api.GET('/api/agents', { params: { query: { archived, cursor, limit: 200 } } })
		);
		items.push(...page.items);
		cursor = page.nextCursor ?? undefined;
	} while (cursor);
	return items;
}

/** The agent and its ETag, for edits with If-Match. */
export async function getAgent(id: string): Promise<{ agent: Agent; etag: string }> {
	const result = await api.GET('/api/agents/{id}', { params: { path: { id } } });
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { agent: result.data as Agent, etag: result.response.headers.get('ETag') ?? '' };
}

export type AgentProfile = Schemas['AgentProfileDto'];

/** The agent's profile (spec 23 §5.2) with the agent's ETag, for quick changes. */
export async function getAgentProfile(
	id: string
): Promise<{ profile: AgentProfile; etag: string }> {
	const result = await api.GET('/api/agents/{id}/profile', { params: { path: { id } } });
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { profile: result.data, etag: result.response.headers.get('ETag') ?? '' };
}

async function withEtag(
	promise: Promise<{ data?: unknown; error?: unknown; response: Response }>
): Promise<{ agent: Agent; etag: string }> {
	const result = await promise;
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { agent: result.data as Agent, etag: result.response.headers.get('ETag') ?? '' };
}

export function createAgent(
	body: Schemas['CreateAgentRequest']
): Promise<{ agent: Agent; etag: string }> {
	return withEtag(api.POST('/api/agents', { body }));
}

export function updateAgent(
	id: string,
	etag: string,
	body: Schemas['UpdateAgentRequest']
): Promise<{ agent: Agent; etag: string }> {
	return withEtag(
		api.PUT('/api/agents/{id}', { params: { path: { id } }, headers: { 'If-Match': etag }, body })
	);
}

export function saveConfig(
	id: string,
	etag: string,
	config: AgentConfig,
	changeNote?: string
): Promise<{ agent: Agent; etag: string }> {
	return withEtag(
		api.PUT('/api/agents/{id}/config', {
			params: { path: { id } },
			headers: { 'If-Match': etag },
			body: { config, changeNote: changeNote?.trim() || null }
		})
	);
}

export function validateConfig(config: AgentConfig): Promise<ValidationResult> {
	return unwrap(api.POST('/api/agents/validate-config', { body: config }));
}

export function setEnabled(id: string, enabled: boolean): Promise<unknown> {
	return unwrap(
		api.PUT('/api/agents/{id}/enabled', { params: { path: { id } }, body: { enabled } })
	);
}

export function listVersions(id: string): Promise<AgentVersionSummary[]> {
	return unwrap(api.GET('/api/agents/{id}/versions', { params: { path: { id } } }));
}

export async function getVersion(
	id: string,
	number: number
): Promise<{ number: number; config: AgentConfig }> {
	const version = await unwrap(
		api.GET('/api/agents/{id}/versions/{number}', { params: { path: { id, number } } })
	);
	return { number: version.number, config: version.config as AgentConfig };
}

export function restoreVersion(
	id: string,
	number: number
): Promise<{ agent: Agent; etag: string }> {
	return withEtag(
		api.POST('/api/agents/{id}/versions/{number}/restore', { params: { path: { id, number } } })
	);
}

export function duplicateAgent(id: string, name: string): Promise<{ agent: Agent; etag: string }> {
	return withEtag(
		api.POST('/api/agents/{id}/duplicate', { params: { path: { id } }, body: { name } })
	);
}

export function archiveAgent(id: string): Promise<unknown> {
	return unwrap(api.POST('/api/agents/{id}/archive', { params: { path: { id } } }));
}

export function unarchiveAgent(id: string): Promise<unknown> {
	return unwrap(api.POST('/api/agents/{id}/unarchive', { params: { path: { id } } }));
}

export function deleteAgent(id: string): Promise<unknown> {
	return unwrap(api.DELETE('/api/agents/{id}', { params: { path: { id } } }));
}

export function listTemplates(): Promise<AgentTemplate[]> {
	return unwrap(api.GET('/api/agent-templates'));
}

export function authHeaders(): Headers {
	const connection = getConnection();
	const headers = new Headers({ 'X-Otomo-Client': connection.client });
	if (connection.token) headers.set('Authorization', `Bearer ${connection.token}`);
	return headers;
}

/** Downloads the agent package zip (spec 05 §5.2). */
export async function exportAgent(id: string): Promise<{ blob: Blob; fileName: string }> {
	const connection = getConnection();
	const response = await fetch(`${connection.baseUrl}/api/agents/${id}/export`, {
		headers: authHeaders(),
		credentials: connection.token ? 'omit' : 'include'
	});
	if (!response.ok) throw await readApiError(response);
	const disposition = response.headers.get('Content-Disposition') ?? '';
	const fileName = /filename="?([^";]+)"?/.exec(disposition)?.[1] ?? 'agent.zip';
	return { blob: await response.blob(), fileName };
}

/** Imports a package zip uploaded as the multipart field `package`. */
export async function importAgent(file: File): Promise<Schemas['ImportAgentResultDto']> {
	const connection = getConnection();
	const form = new FormData();
	form.append('package', file);
	const response = await fetch(`${connection.baseUrl}/api/agents/import`, {
		method: 'POST',
		body: form,
		headers: authHeaders(),
		credentials: connection.token ? 'omit' : 'include'
	});
	if (!response.ok) throw await readApiError(response);
	return (await response.json()) as Schemas['ImportAgentResultDto'];
}

// Approvals (spec 15 §7): the pattern tester.

export type ApprovalTestResult = Schemas['ApprovalTestResult'];
export type ApprovalMode = Schemas['ApprovalMode'];
export type ToolApprovalOverride = Schemas['ToolApprovalOverride'];

export const approvalModes: ApprovalMode[] = ['Ask', 'Auto', 'Never'];

/** How the agent's policy (or the unsaved `config`) decides a call; the auto-approver is never called. */
export function testApproval(
	agentId: string,
	body: { tool: string; arguments?: unknown; config?: AgentConfig }
): Promise<ApprovalTestResult> {
	return unwrap(
		api.POST('/api/agents/{id}/approval-test', { params: { path: { id: agentId } }, body })
	);
}
