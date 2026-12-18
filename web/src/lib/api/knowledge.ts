import { api, getConnection, unwrap, type Schemas } from './client.ts';
import { readApiError, toApiError } from './errors.ts';

// Knowledge bases, documents, search and the graph explorer (spec 11 §5.2, §7). A base's ETag guards its settings.

export type KnowledgeBase = Schemas['KnowledgeBaseDto'];
export type KnowledgeBaseStatus = Schemas['KnowledgeBaseStatus'];
export type KnowledgeDocument = Schemas['KnowledgeDocumentDto'];
export type KnowledgeDocumentStatus = Schemas['KnowledgeDocumentStatus'];
export type KnowledgeChunk = Schemas['KnowledgeChunkDto'];
export type KnowledgeSearchResult = Schemas['KnowledgeSearchResult'];
export type KnowledgeHit = Schemas['KnowledgeHit'];
export type KnowledgeGraph = Schemas['KnowledgeGraphDto'];
export type KnowledgeEntity = Schemas['KnowledgeEntityDto'];
export type ChunkingSettings = Schemas['ChunkingSettings'];
export type GraphExtractionSettings = Schemas['GraphExtractionSettings'];
export type ModelRef = Schemas['ModelRef'];
export type RetrievalMode = NonNullable<Schemas['RetrievalMode']>;
export type KnowledgeBaseRequest = Schemas['CreateKnowledgeBaseRequest'];

export interface KnowledgeBaseWithEtag {
	base: KnowledgeBase;
	etag: string;
}

export const knowledgeQueryKeys = {
	all: ['knowledge-bases'] as const,
	detail: (id: string) => ['knowledge-bases', id] as const,
	documents: (id: string) => ['knowledge-bases', id, 'documents'] as const,
	chunks: (id: string, documentId: string) =>
		['knowledge-bases', id, 'documents', documentId, 'chunks'] as const,
	graph: (id: string, entity: string, depth: number) =>
		['knowledge-bases', id, 'graph', entity, depth] as const,
	entity: (id: string, entityId: string) => ['knowledge-bases', id, 'entities', entityId] as const
};

export const retrievalModes: RetrievalMode[] = ['Auto', 'Vector', 'Keyword', 'Graph'];

export const defaultChunking: ChunkingSettings = {
	targetTokens: 800,
	overlapTokens: 100,
	splitOnHeadings: true
};

export const defaultEntityTypes = [
	'Person',
	'Organization',
	'Location',
	'Product',
	'Concept',
	'Event',
	'Technology'
];

/** Realtime topic of a base's document events (`knowledge.document`). */
export function knowledgeTopic(id: string): string {
	return `knowledge:${id}`;
}

export interface KnowledgeDocumentEvent {
	knowledgeBaseId: string;
	documentId: string;
	status: KnowledgeDocumentStatus;
	errorMessage?: string | null;
}

/** Statuses of a document that is still being ingested. */
export function isIngesting(status: KnowledgeDocumentStatus): boolean {
	return status !== 'Ready' && status !== 'Failed';
}

function withEtag(result: {
	data?: unknown;
	error?: unknown;
	response: Response;
}): KnowledgeBaseWithEtag {
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return {
		base: result.data as KnowledgeBase,
		etag: result.response.headers.get('ETag') ?? ''
	};
}

export function listKnowledgeBases(): Promise<KnowledgeBase[]> {
	return unwrap(api.GET('/api/knowledge-bases'));
}

export async function getKnowledgeBase(id: string): Promise<KnowledgeBaseWithEtag> {
	return withEtag(await api.GET('/api/knowledge-bases/{id}', { params: { path: { id } } }));
}

export async function createKnowledgeBase(
	body: KnowledgeBaseRequest
): Promise<KnowledgeBaseWithEtag> {
	return withEtag(await api.POST('/api/knowledge-bases', { body }));
}

export async function updateKnowledgeBase(
	id: string,
	etag: string,
	body: KnowledgeBaseRequest
): Promise<KnowledgeBaseWithEtag> {
	return withEtag(
		await api.PUT('/api/knowledge-bases/{id}', {
			params: { path: { id } },
			headers: { 'If-Match': etag },
			body
		})
	);
}

export async function deleteKnowledgeBase(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/knowledge-bases/{id}', { params: { path: { id } } }));
}

export async function reindexKnowledgeBase(id: string): Promise<void> {
	await unwrap(api.POST('/api/knowledge-bases/{id}/reindex', { params: { path: { id } } }));
}

export async function listDocuments(id: string): Promise<KnowledgeDocument[]> {
	const documents: KnowledgeDocument[] = [];
	let cursor: string | null = null;
	do {
		const page: Schemas['CursorPageOfKnowledgeDocumentDto'] = await unwrap(
			api.GET('/api/knowledge-bases/{id}/documents', {
				params: { path: { id }, query: { limit: 200, cursor: cursor ?? undefined } }
			})
		);
		documents.push(...page.items);
		cursor = page.nextCursor ?? null;
	} while (cursor);
	return documents;
}

export function addUrl(id: string, url: string): Promise<KnowledgeDocument> {
	return unwrap(
		api.POST('/api/knowledge-bases/{id}/documents/url', {
			params: { path: { id } },
			body: { url }
		})
	);
}

export function addText(id: string, title: string, markdown: string): Promise<KnowledgeDocument> {
	return unwrap(
		api.POST('/api/knowledge-bases/{id}/documents/text', {
			params: { path: { id } },
			body: { title, markdown }
		})
	);
}

export async function deleteDocument(id: string, documentId: string): Promise<void> {
	await unwrap(
		api.DELETE('/api/knowledge-bases/{id}/documents/{docId}', {
			params: { path: { id, docId: documentId } }
		})
	);
}

export async function reingestDocument(id: string, documentId: string): Promise<void> {
	await unwrap(
		api.POST('/api/knowledge-bases/{id}/documents/{docId}/reingest', {
			params: { path: { id, docId: documentId } }
		})
	);
}

export function listChunks(id: string, documentId: string): Promise<KnowledgeChunk[]> {
	return unwrap(
		api.GET('/api/knowledge-bases/{id}/documents/{docId}/chunks', {
			params: { path: { id, docId: documentId } }
		})
	);
}

export function searchKnowledge(
	id: string,
	query: string,
	mode: RetrievalMode,
	topK: number
): Promise<KnowledgeSearchResult> {
	return unwrap(
		api.POST('/api/knowledge-bases/{id}/search', {
			params: { path: { id } },
			body: { query, mode, topK }
		})
	);
}

export function getGraph(
	id: string,
	entity: string,
	depth: number,
	limit = 200
): Promise<KnowledgeGraph> {
	return unwrap(
		api.GET('/api/knowledge-bases/{id}/graph', {
			params: {
				path: { id },
				query: { entity: entity.trim() || undefined, depth, limit }
			}
		})
	);
}

export function getEntity(id: string, entityId: string): Promise<KnowledgeEntity> {
	return unwrap(
		api.GET('/api/knowledge-bases/{id}/graph/entities/{entityId}', {
			params: { path: { id, entityId } }
		})
	);
}

/** Uploads files (multipart, field `files`); the typed client is JSON-only. */
export async function uploadDocuments(id: string, files: File[]): Promise<KnowledgeDocument[]> {
	const connection = getConnection();
	const form = new FormData();
	for (const file of files) form.append('files', file, file.name);
	const headers = new Headers({ 'X-Otomo-Client': connection.client });
	if (connection.token) headers.set('Authorization', `Bearer ${connection.token}`);
	let response: Response;
	try {
		response = await fetch(`${connection.baseUrl}/api/knowledge-bases/${id}/documents`, {
			method: 'POST',
			headers,
			body: form,
			credentials: connection.token ? 'omit' : 'include'
		});
	} catch (error) {
		throw toApiError(0, error instanceof Error ? error.message : undefined);
	}
	if (!response.ok) throw await readApiError(response);
	return (await response.json()) as KnowledgeDocument[];
}

/** The parts of `text` that contain a query word (case-insensitive, words of 3+ letters), for highlighting. */
export function highlight(text: string, query: string): { text: string; match: boolean }[] {
	const words = [
		...new Set(
			query
				.toLowerCase()
				.split(/[^\p{L}\p{N}]+/u)
				.filter((w) => w.length >= 3)
		)
	];
	if (words.length === 0) return [{ text, match: false }];
	const escaped = words.map((w) => w.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'));
	const pattern = new RegExp(`(${escaped.join('|')})`, 'giu');
	return text
		.split(pattern)
		.filter((part) => part !== '')
		.map((part) => ({ text: part, match: words.includes(part.toLowerCase()) }));
}

/** "Base / Title, p. 3 > Heading" like the citation sources the agent sees. */
export function hitSource(hit: KnowledgeHit, withBase = false): string {
	let source = withBase ? `${hit.knowledgeBaseName} / ${hit.documentTitle}` : hit.documentTitle;
	if (hit.page != null) source += `, p. ${hit.page}`;
	if (hit.headings.length) source += ` > ${hit.headings.join(' > ')}`;
	return source;
}

/** Bytes as "12 KB" / "3.4 MB". */
export function formatSize(bytes: number | null | undefined): string {
	if (bytes == null) return '—';
	if (bytes < 1024) return `${bytes} B`;
	if (bytes < 1024 * 1024) return `${Math.round(bytes / 1024)} KB`;
	return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
}

/** The entity types of a comma or newline separated list, trimmed and deduplicated (case-insensitive). */
export function parseEntityTypes(text: string): string[] {
	const seen = new Set<string>();
	const result: string[] = [];
	for (const raw of text.split(/[,\n]/)) {
		const type = raw.trim();
		if (type && !seen.has(type.toLowerCase())) {
			seen.add(type.toLowerCase());
			result.push(type);
		}
	}
	return result;
}
