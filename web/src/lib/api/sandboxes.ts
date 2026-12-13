import { api, getConnection, unwrap, type Schemas } from './client.ts';
import { readApiError, toApiError } from './errors.ts';

// Sandboxes, their files, terminals and ports, and sandbox templates (spec 09 §5.6, §7).

export type SandboxEngine = Schemas['SandboxEngineDto'];
export type Sandbox = Schemas['SandboxDto'];
export type SandboxDetail = Schemas['SandboxDetailDto'];
export type SandboxStatus = NonNullable<Schemas['SandboxStatus']>;
export type SandboxFile = Schemas['SandboxFileDto'];
export type SandboxFileList = Schemas['SandboxFileListDto'];
export type SandboxPort = Schemas['SandboxPortDto'];
export type SandboxTerminal = Schemas['SandboxTerminalDto'];
export type SandboxLog = Schemas['SandboxLogDto'];
export type SandboxTemplate = Schemas['SandboxTemplateDto'];
export type SandboxTemplateRequest = Schemas['SandboxTemplateRequest'];
export type SandboxCommand = 'start' | 'stop' | 'restart' | 'rebuild';

/** `sandbox.status` on the workspace topic. */
export interface SandboxStatusEvent {
	sandboxId: string;
	agentId: string;
	status: SandboxStatus;
	stage: string | null;
	errorCode: string | null;
}

/** `sandboxTemplate.buildLog` and `sandboxTemplate.buildFinished`. */
export interface TemplateBuildLogEvent {
	templateId: string;
	line: string;
}
export interface TemplateBuildFinishedEvent {
	templateId: string;
	ok: boolean;
	imageTag: string;
	built: boolean;
	errorCode: string | null;
	error: string | null;
}

/** The sandbox's working directory; relative paths in the file API start here. */
export const workspacePath = '/home/agent/workspace';

export const queryKeys = {
	engine: ['sandbox', 'engine'] as const,
	sandboxes: (agentId?: string) => ['sandboxes', agentId ?? 'all'] as const,
	sandbox: (id: string) => ['sandbox', id] as const,
	files: (id: string, path: string) => ['sandbox', id, 'files', path] as const,
	ports: (id: string) => ['sandbox', id, 'ports'] as const,
	terminals: (id: string) => ['sandbox', id, 'terminals'] as const,
	logs: (id: string) => ['sandbox', id, 'logs'] as const,
	templates: ['sandbox-templates'] as const,
	template: (id: string) => ['sandbox-templates', id] as const
};

// ── Engine and sandboxes ─────────────────────────────────────────────────────────────────────

/** Asks the server to look for the engine again, then returns what it found. */
export function getEngine(): Promise<SandboxEngine> {
	return unwrap(api.GET('/api/sandbox/engine'));
}

export function listSandboxes(agentId?: string): Promise<Sandbox[]> {
	return unwrap(api.GET('/api/sandboxes', { params: { query: { agentId } } }));
}

/** The agent's sandbox, or null when it has none (sandbox never enabled). */
export async function sandboxOfAgent(agentId: string): Promise<Sandbox | null> {
	return (await listSandboxes(agentId))[0] ?? null;
}

export function getSandbox(id: string): Promise<SandboxDetail> {
	return unwrap(api.GET('/api/sandboxes/{id}', { params: { path: { id } } }));
}

export async function runCommand(id: string, command: SandboxCommand): Promise<void> {
	const params = { params: { path: { id } } };
	switch (command) {
		case 'start':
			await unwrap(api.POST('/api/sandboxes/{id}/start', params));
			break;
		case 'stop':
			await unwrap(api.POST('/api/sandboxes/{id}/stop', params));
			break;
		case 'restart':
			await unwrap(api.POST('/api/sandboxes/{id}/restart', params));
			break;
		case 'rebuild':
			await unwrap(api.POST('/api/sandboxes/{id}/rebuild', params));
			break;
	}
}

export async function deleteSandboxData(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/sandboxes/{id}/data', { params: { path: { id } } }));
}

export function listFiles(id: string, path?: string): Promise<SandboxFileList> {
	return unwrap(
		api.GET('/api/sandboxes/{id}/files', { params: { path: { id }, query: { path } } })
	);
}

export function listPorts(id: string): Promise<SandboxPort[]> {
	return unwrap(api.GET('/api/sandboxes/{id}/ports', { params: { path: { id } } }));
}

export function listTerminals(id: string): Promise<SandboxTerminal[]> {
	return unwrap(api.GET('/api/sandboxes/{id}/terminals', { params: { path: { id } } }));
}

export async function closeTerminal(id: string, session: string): Promise<void> {
	await unwrap(
		api.DELETE('/api/sandboxes/{id}/terminals/{session}', {
			params: { path: { id, session } }
		})
	);
}

export function listLogs(
	id: string,
	cursor?: string
): Promise<Schemas['CursorPageOfSandboxLogDto']> {
	return unwrap(
		api.GET('/api/sandboxes/{id}/logs', {
			params: { path: { id }, query: { cursor, limit: 100 } }
		})
	);
}

// Raw requests (file bodies, downloads): the typed client is JSON-only.

async function send(path: string, init: RequestInit = {}): Promise<Response> {
	const connection = getConnection();
	const headers = new Headers(init.headers);
	headers.set('X-Otomo-Client', connection.client);
	if (connection.token) headers.set('Authorization', `Bearer ${connection.token}`);
	let response: Response;
	try {
		response = await fetch(`${connection.baseUrl}${path}`, {
			...init,
			headers,
			credentials: connection.token ? 'omit' : 'include'
		});
	} catch (error) {
		throw toApiError(0, error instanceof Error ? error.message : undefined);
	}
	if (!response.ok) throw await readApiError(response);
	return response;
}

const fileQuery = (path: string) => `path=${encodeURIComponent(path)}`;

/** A file's bytes (previews; the server sends active content as text/plain). */
export async function readFile(id: string, path: string): Promise<Blob> {
	return (await send(`/api/sandboxes/${id}/files/content?${fileQuery(path)}`)).blob();
}

export async function uploadToSandbox(id: string, path: string, body: Blob): Promise<void> {
	await send(`/api/sandboxes/${id}/files/content?${fileQuery(path)}`, { method: 'PUT', body });
}

/** Saves a blob with a download link; native apps get a save dialog with spec 21. */
export function saveBlob(blob: Blob, name: string): void {
	const url = URL.createObjectURL(blob);
	const link = document.createElement('a');
	link.href = url;
	link.download = name;
	link.click();
	setTimeout(() => URL.revokeObjectURL(url), 1000);
}

export async function downloadFile(id: string, path: string): Promise<void> {
	const response = await send(
		`/api/sandboxes/${id}/files/content?${fileQuery(path)}&download=true`
	);
	saveBlob(await response.blob(), baseName(path));
}

/** A tar of `/home/agent`; it may contain CLI credentials the agent logged in with. */
export async function exportSandbox(id: string): Promise<void> {
	const response = await send(`/api/sandboxes/${id}/export`, { method: 'POST' });
	const name = /filename="?([^";]+)"?/.exec(response.headers.get('Content-Disposition') ?? '')?.[1];
	saveBlob(await response.blob(), name ?? 'sandbox.tar');
}

/** The terminal WebSocket URL; native apps pass their token as `access_token` (browsers send the cookie). */
export function terminalUrl(
	id: string,
	session: string,
	size: { cols: number; rows: number },
	connection = getConnection(),
	location: { protocol: string; host: string } = globalThis.location
): string {
	const base = connection.baseUrl
		? new URL(connection.baseUrl)
		: new URL(`${location.protocol}//${location.host}`);
	const protocol = base.protocol === 'https:' ? 'wss:' : 'ws:';
	const query = new URLSearchParams({
		session,
		cols: String(size.cols),
		rows: String(size.rows)
	});
	if (connection.token) query.set('access_token', connection.token);
	return `${protocol}//${base.host}${base.pathname.replace(/\/$/, '')}/ws/sandboxes/${id}/terminal?${query}`;
}

/** The absolute preview URL of a listening port. */
export function previewUrl(port: SandboxPort, connection = getConnection()): string {
	return `${connection.baseUrl}${port.previewPath}`;
}

// ── Templates ────────────────────────────────────────────────────────────────────────────────

export function listSandboxTemplates(): Promise<SandboxTemplate[]> {
	return unwrap(api.GET('/api/sandbox-templates'));
}

function withEtag(result: { data?: unknown; error?: unknown; response: Response }): {
	template: SandboxTemplate;
	etag: string;
} {
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return {
		template: result.data as SandboxTemplate,
		etag: result.response.headers.get('ETag') ?? ''
	};
}

export async function getSandboxTemplate(
	id: string
): Promise<{ template: SandboxTemplate; etag: string }> {
	return withEtag(await api.GET('/api/sandbox-templates/{id}', { params: { path: { id } } }));
}

export async function createSandboxTemplate(
	body: SandboxTemplateRequest
): Promise<{ template: SandboxTemplate; etag: string }> {
	return withEtag(await api.POST('/api/sandbox-templates', { body }));
}

export async function updateSandboxTemplate(
	id: string,
	etag: string,
	body: SandboxTemplateRequest
): Promise<{ template: SandboxTemplate; etag: string }> {
	return withEtag(
		await api.PUT('/api/sandbox-templates/{id}', {
			params: { path: { id } },
			headers: { 'If-Match': etag },
			body
		})
	);
}

export async function deleteSandboxTemplate(id: string, etag: string): Promise<void> {
	await unwrap(
		api.DELETE('/api/sandbox-templates/{id}', {
			params: { path: { id } },
			headers: { 'If-Match': etag }
		})
	);
}

export async function copySandboxTemplate(id: string): Promise<SandboxTemplate> {
	return unwrap(api.POST('/api/sandbox-templates/{id}/copy', { params: { path: { id } } }));
}

export function buildSandboxTemplate(id: string): Promise<Schemas['TemplateBuildStarted']> {
	return unwrap(api.POST('/api/sandbox-templates/{id}/build', { params: { path: { id } } }));
}

// ── Helpers ──────────────────────────────────────────────────────────────────────────────────

export function baseName(path: string): string {
	const trimmed = path.replace(/\/+$/, '');
	return trimmed.slice(trimmed.lastIndexOf('/') + 1) || trimmed;
}

/** The parent of an absolute path, or null at `/`. */
export function parentPath(path: string): string | null {
	const trimmed = path.replace(/\/+$/, '');
	if (!trimmed) return null;
	const index = trimmed.lastIndexOf('/');
	return index <= 0 ? '/' : trimmed.slice(0, index);
}

/** `name` inside `dir` (absolute). */
export function joinPath(dir: string, name: string): string {
	return `${dir.replace(/\/+$/, '')}/${name.replace(/^\/+/, '')}`;
}

const imageTypes = /\.(png|jpe?g|gif|webp|bmp|ico|avif)$/i;
const textTypes =
	/\.(txt|md|markdown|json|jsonl|ya?ml|toml|ini|cfg|conf|csv|tsv|log|xml|html?|css|scss|js|mjs|cjs|ts|tsx|jsx|svelte|vue|py|rb|go|rs|java|kt|cs|fs|c|h|cpp|hpp|sh|bash|zsh|ps1|sql|env|gitignore|dockerfile|lock)$/i;

/** How the file browser previews a file. SVGs are text: as images they could run scripts. */
export function previewKind(name: string): 'image' | 'text' | 'none' {
	if (imageTypes.test(name)) return 'image';
	if (textTypes.test(name) || !name.includes('.') || /\.svg$/i.test(name)) return 'text';
	return 'none';
}

/** Largest preview the file browser loads. */
export const maxPreviewBytes = 1024 * 1024;

export function formatBytes(bytes: number | null | undefined): string {
	if (bytes === null || bytes === undefined) return '–';
	const units = ['B', 'KB', 'MB', 'GB', 'TB'];
	let value = bytes;
	let unit = 0;
	while (value >= 1024 && unit < units.length - 1) {
		value /= 1024;
		unit++;
	}
	return `${unit === 0 ? value : value.toFixed(value < 10 ? 1 : 0)} ${units[unit]}`;
}

export type StatusTone = 'ok' | 'busy' | 'idle' | 'error';

export function statusTone(status: SandboxStatus | null | undefined): StatusTone {
	switch (status) {
		case 'Running':
			return 'ok';
		case 'Provisioning':
		case 'Deleting':
			return 'busy';
		case 'Failed':
			return 'error';
		default:
			return 'idle';
	}
}

/** Which lifecycle buttons make sense in a state. */
export function allowedCommands(status: SandboxStatus | null | undefined): SandboxCommand[] {
	switch (status) {
		case 'Running':
			return ['stop', 'restart', 'rebuild'];
		case 'Provisioning':
		case 'Deleting':
			return ['stop'];
		default:
			return ['start', 'rebuild'];
	}
}

/** Terminal session names the server accepts. */
export const sessionNamePattern = /^[A-Za-z0-9_-]{1,32}$/;

/** The next free `shell-N` name. */
export function nextSessionName(existing: string[]): string {
	for (let i = 2; ; i++) {
		const name = `shell-${i}`;
		if (!existing.includes(name)) return name;
	}
}

/** Env var rows as the editor shows them, and back. */
export interface EnvRow {
	name: string;
	value: string;
}

export function envRows(vars: Record<string, string> | null | undefined): EnvRow[] {
	return Object.entries(vars ?? {}).map(([name, value]) => ({ name, value }));
}

export function envRecord(rows: EnvRow[]): Record<string, string> {
	const record: Record<string, string> = {};
	for (const row of rows) {
		const name = row.name.trim();
		if (name) record[name] = row.value;
	}
	return record;
}

/**
 * Example presets for the template editor (spec 09 §7). The fragment runs as root on the Debian base image; tools go
 * outside `/home/agent`, which is the sandbox's volume and hides whatever the image put there.
 */
export const templatePresets: { key: string; label: string; dockerfile: string }[] = [
	{
		key: 'powershell',
		label: 'PowerShell',
		dockerfile: [
			'RUN . /etc/os-release \\',
			'    && curl -fsSL "https://packages.microsoft.com/config/debian/${VERSION_ID}/packages-microsoft-prod.deb" -o /tmp/ms.deb \\',
			'    && dpkg -i /tmp/ms.deb && rm /tmp/ms.deb \\',
			'    && apt-get update && apt-get install -y powershell \\',
			'    && rm -rf /var/lib/apt/lists/*'
		].join('\n')
	},
	{
		key: 'dotnet',
		label: '.NET SDK',
		dockerfile: [
			'ENV DOTNET_ROOT=/usr/share/dotnet DOTNET_CLI_TELEMETRY_OPTOUT=1',
			'RUN curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel LTS --install-dir /usr/share/dotnet \\',
			'    && ln -s /usr/share/dotnet/dotnet /usr/local/bin/dotnet'
		].join('\n')
	},
	{
		key: 'rust',
		label: 'Rust',
		dockerfile: [
			'ENV RUSTUP_HOME=/usr/local/rustup CARGO_HOME=/usr/local/cargo PATH=/usr/local/cargo/bin:$PATH',
			'RUN curl --proto "=https" --tlsv1.2 -sSf https://sh.rustup.rs | sh -s -- -y --profile minimal \\',
			'    && chmod -R a+w /usr/local/rustup /usr/local/cargo'
		].join('\n')
	},
	{
		key: 'go',
		label: 'Go',
		dockerfile: [
			'RUN apt-get update && apt-get install -y golang-go \\',
			'    && rm -rf /var/lib/apt/lists/*'
		].join('\n')
	}
];
