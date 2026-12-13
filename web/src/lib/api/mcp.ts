import { api, unwrap, type Schemas } from './client.ts';
import { toApiError } from './errors.ts';

// MCP servers (spec 13 §5.3, §7). Secrets are write-only: the server lists their names and hints, never values.
// A server's ETag is its concurrency stamp; the list has none, so editing loads the server first.

export type McpServer = Schemas['McpServerDto'];
export type McpServerRequest = Schemas['McpServerRequest'];
export type McpTool = Schemas['McpToolDto'];
export type McpTestResult = Schemas['McpTestResult'];
export type McpImportResult = Schemas['McpImportResult'];
export type McpTransport = NonNullable<Schemas['McpTransport']>;
export type McpAuth = NonNullable<Schemas['McpAuth']>;
export type McpSecretInput = Schemas['McpSecretInput'];
export type ToolApprovalOverride = NonNullable<Schemas['ToolApprovalOverride']>;

export interface McpServerWithEtag {
	server: McpServer;
	etag: string;
}

export const mcpQueryKeys = {
	all: ['mcp-servers'] as const,
	tools: (id: string) => ['mcp-servers', id, 'tools'] as const
};

/** Same pattern as the server. */
export const mcpNamePattern = /^[A-Za-z0-9][A-Za-z0-9_-]{0,47}$/;

/** Statuses the server reports (`McpServerStatus`). */
export type McpStatus = 'connected' | 'error' | 'needs_reauth' | 'unknown';

function withEtag(result: {
	data?: unknown;
	error?: unknown;
	response: Response;
}): McpServerWithEtag {
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { server: result.data as McpServer, etag: result.response.headers.get('ETag') ?? '' };
}

export function listMcpServers(): Promise<McpServer[]> {
	return unwrap(api.GET('/api/mcp-servers'));
}

export async function getMcpServer(id: string): Promise<McpServerWithEtag> {
	return withEtag(await api.GET('/api/mcp-servers/{id}', { params: { path: { id } } }));
}

export async function createMcpServer(body: McpServerRequest): Promise<McpServerWithEtag> {
	return withEtag(await api.POST('/api/mcp-servers', { body }));
}

export async function updateMcpServer(
	id: string,
	etag: string,
	body: McpServerRequest
): Promise<McpServerWithEtag> {
	return withEtag(
		await api.PUT('/api/mcp-servers/{id}', {
			params: { path: { id } },
			headers: { 'If-Match': etag },
			body
		})
	);
}

export async function deleteMcpServer(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/mcp-servers/{id}', { params: { path: { id } } }));
}

export function importMcpServers(json: string): Promise<McpImportResult> {
	return unwrap(api.POST('/api/mcp-servers/import', { body: { json } }));
}

/** Connects and lists the tools; stdio servers run in <paramref name="agentId"/>'s sandbox. */
export function testMcpServer(id: string, agentId?: string | null): Promise<McpTestResult> {
	return unwrap(
		api.POST('/api/mcp-servers/{id}/test', {
			params: { path: { id } },
			body: { agentId: agentId ?? null }
		})
	);
}

export function listMcpTools(id: string): Promise<McpTool[]> {
	return unwrap(api.GET('/api/mcp-servers/{id}/tools', { params: { path: { id } } }));
}

/** Starts the OAuth sign-in; the browser goes to the returned URL and comes back to /settings/mcp. */
export async function startMcpOAuth(id: string): Promise<string> {
	const result = await unwrap(
		api.POST('/api/mcp-servers/{id}/oauth/start', { params: { path: { id } } })
	);
	return result.authorizationUrl;
}

export async function disconnectMcpOAuth(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/mcp-servers/{id}/oauth', { params: { path: { id } } }));
}

// ---- the editor's form ----------------------------------------------------------------------------------------

export interface KeyValueRow {
	key: string;
	value: string;
}

/** A secret row: `existing` rows keep their stored value while `value` stays empty. */
export interface SecretRow {
	key: string;
	value: string;
	existing: boolean;
	hint?: string | null;
}

export interface McpForm {
	name: string;
	transport: McpTransport;
	command: string;
	/** One argument per line. */
	args: string;
	env: KeyValueRow[];
	secretEnv: SecretRow[];
	url: string;
	headers: KeyValueRow[];
	secretHeaders: SecretRow[];
	auth: McpAuth;
	/** Empty keeps the stored token. */
	bearerToken: string;
	hasBearerToken: boolean;
	defaultApproval: ToolApprovalOverride;
	enabled: boolean;
}

export function emptyMcpForm(): McpForm {
	return {
		name: '',
		transport: 'Http',
		command: '',
		args: '',
		env: [],
		secretEnv: [],
		url: '',
		headers: [],
		secretHeaders: [],
		auth: 'None',
		bearerToken: '',
		hasBearerToken: false,
		defaultApproval: 'Inherit',
		enabled: true
	};
}

export function mcpFormFromServer(server: McpServer): McpForm {
	const rows = (map: Record<string, string>) =>
		Object.entries(map).map(([key, value]) => ({ key, value }));
	return {
		name: server.name,
		transport: server.transport,
		command: server.command ?? '',
		args: server.args.join('\n'),
		env: rows(server.env),
		secretEnv: server.secretEnv.map((s) => ({
			key: s.name,
			value: '',
			existing: true,
			hint: s.hint
		})),
		url: server.url ?? '',
		headers: rows(server.headers),
		secretHeaders: server.secretHeaders.map((s) => ({
			key: s.name,
			value: '',
			existing: true,
			hint: s.hint
		})),
		auth: server.auth,
		bearerToken: '',
		hasBearerToken: server.hasBearerToken,
		defaultApproval: server.defaultApproval,
		enabled: server.enabled
	};
}

function plain(rows: KeyValueRow[]): Record<string, string> {
	const result: Record<string, string> = {};
	for (const row of rows) {
		const key = row.key.trim();
		if (key) result[key] = row.value;
	}
	return result;
}

/** New values become secrets; an existing row left empty keeps its secret (`{}`); removed rows are deleted. */
function secrets(rows: SecretRow[]): Record<string, McpSecretInput> {
	const result: Record<string, McpSecretInput> = {};
	for (const row of rows) {
		const key = row.key.trim();
		if (!key) continue;
		if (row.value) result[key] = { value: row.value };
		else if (row.existing) result[key] = {};
	}
	return result;
}

export function mcpRequestFromForm(form: McpForm): McpServerRequest {
	const common = {
		name: form.name.trim(),
		transport: form.transport,
		defaultApproval: form.defaultApproval,
		enabled: form.enabled
	};
	if (form.transport === 'Stdio') {
		return {
			...common,
			command: form.command.trim(),
			args: form.args
				.split('\n')
				.map((a) => a.trim())
				.filter((a) => a.length > 0),
			env: plain(form.env),
			secretEnv: secrets(form.secretEnv),
			auth: 'None'
		};
	}
	return {
		...common,
		url: form.url.trim(),
		headers: plain(form.headers),
		secretHeaders: secrets(form.secretHeaders),
		auth: form.auth,
		bearerToken: form.auth === 'Bearer' && form.bearerToken ? { value: form.bearerToken } : null
	};
}

/** Problems the form can show before saving; the server checks the same and more. */
export function mcpFormProblems(
	form: McpForm
): Partial<Record<'name' | 'command' | 'url' | 'bearerToken', string>> {
	const problems: Partial<Record<'name' | 'command' | 'url' | 'bearerToken', string>> = {};
	if (!mcpNamePattern.test(form.name.trim())) problems.name = 'mcp.form.nameInvalid';
	if (form.transport === 'Stdio' && !form.command.trim())
		problems.command = 'mcp.form.commandRequired';
	if (form.transport === 'Http') {
		try {
			const url = new URL(form.url.trim());
			if (url.protocol !== 'http:' && url.protocol !== 'https:')
				problems.url = 'mcp.form.urlInvalid';
		} catch {
			problems.url = 'mcp.form.urlInvalid';
		}
		if (form.auth === 'Bearer' && !form.bearerToken && !form.hasBearerToken) {
			problems.bearerToken = 'mcp.form.tokenRequired';
		}
	}
	return problems;
}

/** The annotation hints a tool sent, for the test results (`readOnlyHint` → `readOnly`). */
export function toolHints(tool: McpTool): string[] {
	const annotations = tool.annotations as Record<string, unknown> | null | undefined;
	if (!annotations || typeof annotations !== 'object') return [];
	return Object.entries(annotations)
		.filter(([key, value]) => key.endsWith('Hint') && value === true)
		.map(([key]) => key.slice(0, -'Hint'.length));
}

/** The client configuration other apps use to reach otomo's MCP server (spec 13 §7). */
export function mcpClientConfig(origin: string): string {
	return JSON.stringify(
		{
			mcpServers: {
				otomo: {
					type: 'http',
					url: `${origin.replace(/\/$/, '')}/mcp`,
					headers: { Authorization: 'Bearer <device token>' }
				}
			}
		},
		null,
		2
	);
}
