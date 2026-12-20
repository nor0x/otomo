import { api, getConnection, unwrap, type ApiConnection, type Schemas } from './client.ts';
import { readApiError } from './errors.ts';
import { saveBlob } from './sandboxes.ts';

// Artifacts, their versions and files (spec 14 §5.5). Files are untrusted: HTML and SVG are only ever shown in a
// sandboxed iframe or as an image, never inserted into otomo's own document.

export type Artifact = Schemas['ArtifactDto'];
export type ArtifactDetail = Schemas['ArtifactDetailDto'];
export type ArtifactVersion = Schemas['ArtifactVersionDto'];
export type ArtifactVersionSummary = Schemas['ArtifactVersionSummaryDto'];
export type ArtifactFile = Schemas['ArtifactFileDto'];
export type OutputKind = Schemas['OutputKind'];

export const outputKinds: OutputKind[] = [
	'Markdown',
	'Code',
	'Chart',
	'Html',
	'Pdf',
	'Docx',
	'Xlsx',
	'Pptx',
	'Json',
	'Custom',
	'OpenUi'
];

export interface ArtifactFilter {
	agentId?: string;
	threadId?: string;
	kind?: OutputKind;
	pinned?: boolean;
	q?: string;
	archived?: boolean;
}

export const artifactQueryKeys = {
	all: ['artifacts'] as const,
	list: (filter: ArtifactFilter) => ['artifacts', 'list', filter] as const,
	detail: (id: string) => ['artifacts', id] as const,
	version: (id: string, number: number) => ['artifacts', id, 'versions', number] as const,
	text: (id: string, number: number, path: string) =>
		['artifacts', id, 'versions', number, 'text', path] as const
};

/** Realtime events (spec 14 §7) on the workspace topic and the thread's topic. */
export const artifactEvents = ['artifact.published', 'artifact.updated', 'artifact.deleted'];

export interface ArtifactEvent {
	artifactId: string;
	versionId?: string;
	versionNumber?: number;
	title?: string;
	agentId: string;
	threadId?: string | null;
}

/** The `artifact.published` entry in a thread (spec 02 §4). */
export interface ArtifactPublishedPayload {
	artifactId: string;
	artifactVersionId: string;
	title: string;
	kind: OutputKind;
}

export async function listArtifacts(
	filter: ArtifactFilter = {},
	cursor?: string,
	limit = 50
): Promise<Schemas['CursorPageOfArtifactDto']> {
	return unwrap(
		api.GET('/api/artifacts', {
			params: {
				query: {
					agentId: filter.agentId,
					threadId: filter.threadId,
					kind: filter.kind,
					pinned: filter.pinned,
					q: filter.q || undefined,
					archived: filter.archived,
					cursor,
					limit
				}
			}
		})
	);
}

export function getArtifact(id: string): Promise<ArtifactDetail> {
	return unwrap(api.GET('/api/artifacts/{id}', { params: { path: { id } } }));
}

export function getArtifactVersion(id: string, number: number): Promise<ArtifactVersion> {
	return unwrap(
		api.GET('/api/artifacts/{id}/versions/{number}', { params: { path: { id, number } } })
	);
}

export function updateArtifact(
	id: string,
	body: { title?: string; pinned?: boolean }
): Promise<ArtifactDetail> {
	return unwrap(api.PATCH('/api/artifacts/{id}', { params: { path: { id } }, body }));
}

export async function archiveArtifact(id: string, archived = true): Promise<void> {
	await unwrap(
		archived
			? api.POST('/api/artifacts/{id}/archive', { params: { path: { id } } })
			: api.POST('/api/artifacts/{id}/unarchive', { params: { path: { id } } })
	);
}

export async function deleteArtifact(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/artifacts/{id}', { params: { path: { id } } }));
}

export function addArtifactToKnowledge(
	id: string,
	number: number,
	knowledgeBaseId: string,
	path?: string
): Promise<Schemas['KnowledgeDocumentDto']> {
	return unwrap(
		api.POST('/api/artifacts/{id}/versions/{number}/to-knowledge', {
			params: { path: { id, number } },
			body: { knowledgeBaseId, path: path ?? null }
		})
	);
}

/** Path segments are encoded one by one, so `/` stays a separator. */
function encodePath(path: string): string {
	return path.split('/').map(encodeURIComponent).join('/');
}

/** The server path of a file of a version, for {@link frameUrl}. */
export function artifactFilePath(id: string, number: number, path: string): string {
	return `/api/artifacts/${id}/versions/${number}/files/${encodePath(path)}`;
}

/** The URL of a file of a version (for links and the browser's sandboxed iframe). */
export function artifactFileUrl(
	id: string,
	number: number,
	path: string,
	connection: ApiConnection = getConnection()
): string {
	return `${connection.baseUrl}${artifactFilePath(id, number, path)}`;
}

export function artifactDownloadUrl(
	id: string,
	number: number,
	connection = getConnection()
): string {
	return `${connection.baseUrl}/api/artifacts/${id}/versions/${number}/download`;
}

export function artifactPreviewUrl(
	id: string,
	number: number,
	connection = getConnection()
): string {
	return `${connection.baseUrl}/api/artifacts/${id}/versions/${number}/preview`;
}

/** The artifact page of the web app (also returned by `publish_artifact` as `url`). */
export function artifactPageUrl(id: string, number?: number): string {
	return number ? `/artifacts/${id}?version=${number}` : `/artifacts/${id}`;
}

/** Fetches a URL of the API with the connection's credentials (cookie or bearer token). */
export async function fetchArtifactResource(
	url: string,
	connection = getConnection()
): Promise<Response> {
	const headers = new Headers({ 'X-Otomo-Client': connection.client });
	if (connection.token) headers.set('Authorization', `Bearer ${connection.token}`);
	const response = await fetch(url, {
		headers,
		credentials: connection.token ? 'omit' : 'include'
	});
	if (!response.ok) throw await readApiError(response);
	return response;
}

/** Most text a renderer reads into memory (a larger file is offered as a download). */
export const maxTextBytes = 2 * 1024 * 1024;

export async function fetchArtifactText(id: string, number: number, path: string): Promise<string> {
	return (await fetchArtifactResource(artifactFileUrl(id, number, path))).text();
}

export async function fetchArtifactBytes(url: string): Promise<ArrayBuffer> {
	return (await fetchArtifactResource(url)).arrayBuffer();
}

/** An object URL of a file (images in native apps, which cannot send the session cookie). Revoke it when done. */
export async function artifactObjectUrl(url: string): Promise<string> {
	const blob = await (await fetchArtifactResource(url)).blob();
	return URL.createObjectURL(blob);
}

/** Saves a version: the file, or a zip of all files. */
export async function downloadArtifact(
	id: string,
	number: number,
	fallbackName: string
): Promise<void> {
	const response = await fetchArtifactResource(artifactDownloadUrl(id, number));
	const name = fileNameOf(response.headers.get('Content-Disposition')) ?? fallbackName;
	saveBlob(await response.blob(), name);
}

/** The file name of a `Content-Disposition` header (`filename*` first). */
export function fileNameOf(header: string | null): string | null {
	if (!header) return null;
	const star = /filename\*=UTF-8''([^;]+)/i.exec(header);
	if (star?.[1]) {
		try {
			return decodeURIComponent(star[1]);
		} catch {
			// fall through
		}
	}
	const plain = /filename="?([^";]+)"?/i.exec(header);
	return plain?.[1] ?? null;
}

/** MIME types that run code when opened as a page: only ever in a sandboxed iframe. */
export function isActiveContent(mimeType: string): boolean {
	const type = mimeType.split(';')[0].trim().toLowerCase();
	return (
		type === 'text/html' ||
		type === 'image/svg+xml' ||
		type === 'application/xhtml+xml' ||
		type === 'application/xml' ||
		type === 'text/xml'
	);
}

export function formatBytes(bytes: number): string {
	if (bytes < 1024) return `${bytes} B`;
	if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
	return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
}
