import { authHeaders } from './agents.ts';
import { api, getConnection, unwrap, type Schemas } from './client.ts';
import { fetchArtifactResource } from './artifacts.ts';
import { readApiError, toApiError } from './errors.ts';
import type { ResolvedDesign } from './home.ts';
import { saveBlob } from './sandboxes.ts';

// Home design packs (spec 26 §5.1, §6.4): the packs, their files and versions, writing the local pack, validation,
// the editor's draft preview, restore and clone to customize.

export type PackSummary = Schemas['HomePackSummaryDto'];
export type Pack = Schemas['HomePackDto'];
export type PackItem = Schemas['HomePackItemDto'];
export type PackVersion = Schemas['HomePackVersionDto'];
export type PackIssue = Schemas['HomePackIssue'];
export type PackValidation = Schemas['HomePackValidationDto'];
export type PackWriteResult = Schemas['HomePackWriteResultDto'];
export type PackImportPreview = Schemas['HomePackImportPreviewDto'];
export type PackUpdate = Schemas['HomePackUpdateDto'];

/** The local pack: the user's own designs, themes and blocks (spec 26 §4.1). */
export const localPackKey = 'local/local';

/** A file change for {@link writePackFiles}: text, binary as base64, or null to delete. */
export type PackFileChange = string | { base64: string } | null;

export const packQueryKeys = {
	all: ['home', 'packs'] as const,
	list: ['home', 'packs', 'list'] as const,
	pack: (id: string) => ['home', 'packs', id] as const,
	versions: (id: string) => ['home', 'packs', id, 'versions'] as const,
	file: (id: string, version: number, path: string) =>
		['home', 'packs', id, 'file', version, path] as const
};

/** Every pack of the workspace, the built-in pack first. */
export async function listPacks(): Promise<PackSummary[]> {
	const items: PackSummary[] = [];
	let cursor: string | undefined;
	do {
		const page = await unwrap(
			api.GET('/api/home/packs', { params: { query: { limit: 100, cursor } } })
		);
		items.push(...page.items);
		cursor = page.nextCursor ?? undefined;
	} while (cursor);
	return items;
}

/** A pack with its ETag, for writes with If-Match. */
export async function getPack(id: string): Promise<{ pack: Pack; etag: string }> {
	const result = await api.GET('/api/home/packs/{id}', { params: { path: { id } } });
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { pack: result.data, etag: result.response.headers.get('ETag') ?? '' };
}

/** The kept versions of a pack, newest first. */
export function getPackVersions(id: string): Promise<PackVersion[]> {
	return unwrap(api.GET('/api/home/packs/{id}/versions', { params: { path: { id } } }));
}

const encodePath = (path: string) => path.split('/').map(encodeURIComponent).join('/');

/** The URL of a pack file (`version` a number or `current`). */
export function packFileUrl(id: string, version: number | 'current', path: string): string {
	return `${getConnection().baseUrl}/api/home/packs/${id}/versions/${version}/files/${encodePath(path)}`;
}

/** A text file of a pack. */
export async function readPackFile(
	id: string,
	version: number | 'current',
	path: string
): Promise<string> {
	return (await fetchArtifactResource(packFileUrl(id, version, path))).text();
}

const changesBody = (files: Record<string, PackFileChange>, changeNote: string | null) => ({
	// The generated type of the files map is too narrow for text, base64 and null.
	files: files as unknown as Record<string, never>,
	changeNote
});

/** Writes files of the local pack as one new version; returns the new ETag with the result. */
export async function writePackFiles(
	id: string,
	files: Record<string, PackFileChange>,
	changeNote: string | null,
	etag: string
): Promise<{ result: PackWriteResult; etag: string }> {
	const response = await api.PUT('/api/home/packs/{id}/files', {
		params: { path: { id } },
		headers: { 'If-Match': etag },
		body: changesBody(files, changeNote)
	});
	if (!response.response.ok || !response.data) {
		throw toApiError(response.response.status, response.error, response.response.statusText);
	}
	return { result: response.data, etag: response.response.headers.get('ETag') ?? '' };
}

/** Validates the pack as if `files` were written; saves nothing. */
export function validatePack(
	id: string,
	files: Record<string, PackFileChange>
): Promise<PackValidation> {
	return unwrap(
		api.POST('/api/home/packs/{id}/validate', {
			params: { path: { id } },
			body: changesBody(files, null)
		})
	);
}

/** A design of the local pack resolved with unsaved files (the code editor's live preview). */
export function previewDesign(
	id: string,
	design: string,
	files: Record<string, PackFileChange>
): Promise<ResolvedDesign> {
	return unwrap(
		api.POST('/api/home/packs/{id}/preview', {
			params: { path: { id }, query: { design } },
			body: changesBody(files, null)
		})
	);
}

/** Saves the files of version `number` of the local pack as a new version. */
export function restorePackVersion(id: string, number: number): Promise<PackWriteResult> {
	return unwrap(
		api.POST('/api/home/packs/{id}/versions/{number}/restore', {
			params: { path: { id, number } }
		})
	);
}

/** Copies a design into the local pack (clone to customize); returns the copy's reference. */
export async function cloneDesign(ref: string, newName: string | null = null): Promise<string> {
	const result = await unwrap(api.POST('/api/home/designs/clone', { body: { ref, newName } }));
	return result.ref;
}

/** `<author>/<pack>#<name>` → its parts. */
export function splitRef(ref: string): { pack: string; name: string } {
	const at = ref.indexOf('#');
	return { pack: ref.slice(0, at), name: ref.slice(at + 1) };
}

// Sharing (spec 26 §6.9)

/** What the local pack's export asks for; other packs export as they are. */
export type PackExportOptions = {
	name: string;
	title?: string;
	author: string;
	version: string;
	license?: string;
	description?: string;
	/** Design names; empty: everything. */
	items?: string[];
};

/** Downloads a pack as `<author>-<name>-<version>.otomo-pack.zip`. */
export async function exportPack(id: string, options?: PackExportOptions): Promise<void> {
	const query = options
		? { ...options, items: options.items?.length ? options.items.join(',') : undefined }
		: undefined;
	const result = await api.GET('/api/home/packs/{id}/export', {
		params: { path: { id }, query },
		parseAs: 'blob'
	});
	if (!result.response.ok || !(result.data instanceof Blob)) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	const disposition = result.response.headers.get('Content-Disposition') ?? '';
	saveBlob(result.data, /filename="?([^";]+)"?/.exec(disposition)?.[1] ?? 'pack.otomo-pack.zip');
}

/** Where a pack comes from: an uploaded zip, a URL (an https zip or a GitHub repository) or a gallery entry. */
export type PackOrigin =
	| { file: File }
	| { url: string; sha256?: string }
	| { gallery: { indexUrl: string; key: string } };

/** Previews (`dryRun`) or installs a pack; an older version than installed needs `downgrade`. */
export async function importPack(
	origin: PackOrigin,
	options: { dryRun: true; downgrade?: boolean }
): Promise<PackImportPreview>;
export async function importPack(
	origin: PackOrigin,
	options: { dryRun: false; downgrade?: boolean }
): Promise<Pack>;
export async function importPack(
	origin: PackOrigin,
	options: { dryRun: boolean; downgrade?: boolean }
): Promise<PackImportPreview | Pack> {
	if ('gallery' in origin) {
		// The server downloads the entry's zip and checks it against the index's SHA-256.
		const body = {
			...origin.gallery,
			dryRun: options.dryRun,
			downgrade: options.downgrade ?? false
		};
		const result = await api.POST('/api/home/gallery/install', { body });
		if (!result.response.ok || !result.data) {
			throw toApiError(result.response.status, result.error, result.response.statusText);
		}
		return result.data;
	}
	if ('url' in origin) {
		const body = {
			url: origin.url,
			sha256: origin.sha256 ?? null,
			dryRun: options.dryRun,
			downgrade: options.downgrade ?? false
		};
		const result = await api.POST('/api/home/packs/import-url', { body });
		if (!result.response.ok || !result.data) {
			throw toApiError(result.response.status, result.error, result.response.statusText);
		}
		return result.data;
	}
	const connection = getConnection();
	const form = new FormData();
	form.append('package', origin.file);
	const query = new URLSearchParams({
		dryRun: String(options.dryRun),
		downgrade: String(options.downgrade ?? false)
	});
	const response = await fetch(`${connection.baseUrl}/api/home/packs/import?${query}`, {
		method: 'POST',
		body: form,
		headers: authHeaders(),
		credentials: connection.token ? 'omit' : 'include'
	});
	if (!response.ok) throw await readApiError(response);
	return (await response.json()) as PackImportPreview | Pack;
}

/** "Check for updates": reads the pack's source again and compares versions. */
export function checkPackUpdate(id: string): Promise<PackUpdate> {
	return unwrap(api.POST('/api/home/packs/{id}/check-update', { params: { path: { id } } }));
}

/** Uninstalls an installed pack; homes that used its designs fall back to the default. */
export async function deletePack(id: string): Promise<void> {
	const result = await api.DELETE('/api/home/packs/{id}', { params: { path: { id } } });
	if (!result.response.ok) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
}

// Gallery (spec 26 §6.9)

export type Gallery = Schemas['HomeGalleryDto'];
export type GalleryEntry = Schemas['HomeGalleryEntryDto'];

export const galleryQueryKeys = {
	all: ['home', 'gallery'] as const,
	/** The first page without filters: whether the server has gallery indexes. */
	first: ['home', 'gallery', 'first'] as const,
	/** The Gallery tab's pages (an infinite query). */
	pages: (q: string, tag: string | null) => ['home', 'gallery', 'pages', q, tag] as const
};

/** A page of the configured gallery indexes' entries, read by the server (the browser never contacts the gallery). */
export function getGallery(query: {
	q?: string;
	tag?: string | null;
	cursor?: string;
}): Promise<Gallery> {
	return unwrap(
		api.GET('/api/home/gallery', {
			params: {
				query: {
					q: query.q || undefined,
					tag: query.tag ?? undefined,
					cursor: query.cursor,
					limit: 24
				}
			}
		})
	);
}
