import { api, getConnection, unwrap, type Schemas } from './client.ts';
import { readApiError, toApiError } from './errors.ts';

// Output types (spec 14 §5.5): what an agent produces and how it is checked. Built-ins are read-only; "Copy" makes
// an editable one. Editable types carry an ETag (their concurrency stamp).

export type OutputType = Schemas['OutputTypeDto'];
export type OutputTypeRequest = Schemas['OutputTypeRequest'];
export type OutputValidation = Schemas['OutputValidation'];
export type OutputDelivery = Schemas['OutputDelivery'];
export type OutputKind = Schemas['OutputKind'];

export interface OutputTypeWithEtag {
	type: OutputType;
	etag: string;
}

export const outputTypeQueryKeys = {
	all: ['output-types'] as const,
	detail: (id: string) => ['output-types', id] as const
};

/** Kinds whose output is files, so they need Artifact delivery (mirrors the server's rule). */
export function needsArtifactDelivery(kind: OutputKind): boolean {
	return ['Code', 'Html', 'Pdf', 'Docx', 'Xlsx', 'Pptx'].includes(kind);
}

/** Kinds that can be checked against a JSON schema. */
export function supportsJsonSchema(kind: OutputKind): boolean {
	return kind === 'Json' || kind === 'Chart' || kind === 'Custom';
}

/** Retries allowed after a failed check. */
export const maxRetriesLimit = 5;

function withEtag(result: {
	data?: unknown;
	error?: unknown;
	response: Response;
}): OutputTypeWithEtag {
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { type: result.data as OutputType, etag: result.response.headers.get('ETag') ?? '' };
}

export function listOutputTypes(): Promise<OutputType[]> {
	return unwrap(api.GET('/api/output-types'));
}

export async function getOutputType(id: string): Promise<OutputTypeWithEtag> {
	return withEtag(await api.GET('/api/output-types/{id}', { params: { path: { id } } }));
}

export async function createOutputType(body: OutputTypeRequest): Promise<OutputTypeWithEtag> {
	return withEtag(await api.POST('/api/output-types', { body }));
}

export async function updateOutputType(
	id: string,
	etag: string,
	body: OutputTypeRequest
): Promise<OutputTypeWithEtag> {
	return withEtag(
		await api.PUT('/api/output-types/{id}', {
			params: { path: { id } },
			headers: { 'If-Match': etag },
			body
		})
	);
}

export async function deleteOutputType(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/output-types/{id}', { params: { path: { id } } }));
}

export async function copyOutputType(id: string, name?: string): Promise<OutputTypeWithEtag> {
	return withEtag(
		await api.POST('/api/output-types/{id}/copy', {
			params: { path: { id } },
			body: { name: name ?? null }
		})
	);
}

/** Uploads a template zip (multipart, with `If-Match`). */
export async function uploadOutputTemplate(
	id: string,
	etag: string,
	file: File
): Promise<OutputTypeWithEtag> {
	const connection = getConnection();
	const form = new FormData();
	form.append('file', file);
	const headers = new Headers({ 'X-Otomo-Client': connection.client, 'If-Match': etag });
	if (connection.token) headers.set('Authorization', `Bearer ${connection.token}`);
	const response = await fetch(`${connection.baseUrl}/api/output-types/${id}/template`, {
		method: 'POST',
		body: form,
		headers,
		credentials: connection.token ? 'omit' : 'include'
	});
	if (!response.ok) throw await readApiError(response);
	return { type: (await response.json()) as OutputType, etag: response.headers.get('ETag') ?? '' };
}

export async function removeOutputTemplate(id: string, etag: string): Promise<OutputTypeWithEtag> {
	return withEtag(
		await api.DELETE('/api/output-types/{id}/template', {
			params: { path: { id } },
			headers: { 'If-Match': etag }
		})
	);
}

/** The system prompt's "Output contract" section for a draft, rendered by the server's context builder. */
export async function previewContract(
	type: OutputTypeRequest,
	outputTypeId?: string
): Promise<string> {
	const result = await unwrap(
		api.POST('/api/output-types/contract-preview', {
			body: { type, outputTypeId: outputTypeId ?? null }
		})
	);
	return result.text;
}

/** Problems of a JSON schema text, checked in the browser before saving (the server checks it again). */
export function schemaProblem(text: string): string | null {
	if (!text.trim()) return null;
	let parsed: unknown;
	try {
		parsed = JSON.parse(text);
	} catch (error) {
		return error instanceof Error ? error.message : String(error);
	}
	if (
		parsed === null ||
		(typeof parsed !== 'object' && typeof parsed !== 'boolean') ||
		Array.isArray(parsed)
	) {
		return 'not_an_object';
	}
	return null;
}

/** MIME types from a comma- or line-separated text. */
export function parseMimeTypes(text: string): string[] {
	return text
		.split(/[\s,]+/)
		.map((m) => m.trim())
		.filter(Boolean);
}
