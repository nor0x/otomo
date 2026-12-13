import { api, getConnection, unwrap, type Schemas } from './client.ts';
import { readApiError, toApiError } from './errors.ts';

// The skill library (spec 12 §5.3, §7). A skill's ETag is its version.

export type SkillSummary = Schemas['SkillSummaryDto'];
export type SkillDetail = Schemas['SkillDetailDto'];
export type SkillFile = Schemas['SkillFileDto'];
export type SkillPreview = Schemas['SkillPreviewDto'];
export type SkillSource = NonNullable<Schemas['SkillSource']>;

export interface SkillWithEtag {
	skill: SkillDetail;
	etag: string;
}

export const skillQueryKeys = {
	all: ['skills'] as const,
	detail: (id: string) => ['skills', id] as const,
	file: (id: string, version: number, path: string) =>
		['skills', id, 'files', version, path] as const
};

/** Same pattern as the server: lower-case letters, digits and hyphens, at most 64 characters. */
export const skillNamePattern = /^[a-z0-9][a-z0-9-]{0,63}$/;

export const skillMdPath = 'SKILL.md';

function withEtag(result: { data?: unknown; error?: unknown; response: Response }): SkillWithEtag {
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { skill: result.data as SkillDetail, etag: result.response.headers.get('ETag') ?? '' };
}

export function listSkills(): Promise<SkillSummary[]> {
	return unwrap(api.GET('/api/skills'));
}

export async function getSkill(id: string): Promise<SkillWithEtag> {
	return withEtag(await api.GET('/api/skills/{id}', { params: { path: { id } } }));
}

export async function createSkill(body: {
	name: string;
	description: string;
	body?: string;
}): Promise<SkillWithEtag> {
	return withEtag(await api.POST('/api/skills', { body: { ...body, body: body.body ?? null } }));
}

export async function updateSkillDescription(
	id: string,
	etag: string,
	description: string
): Promise<SkillWithEtag> {
	return withEtag(
		await api.PATCH('/api/skills/{id}', {
			params: { path: { id } },
			headers: { 'If-Match': etag },
			body: { description }
		})
	);
}

export async function setSkillEnabled(id: string, enabled: boolean): Promise<void> {
	await unwrap(
		api.PUT('/api/skills/{id}/enabled', { params: { path: { id } }, body: { enabled } })
	);
}

export async function duplicateSkill(id: string, name: string): Promise<SkillWithEtag> {
	return withEtag(
		await api.POST('/api/skills/{id}/duplicate', { params: { path: { id } }, body: { name } })
	);
}

export async function deleteSkill(id: string): Promise<void> {
	await unwrap(api.DELETE('/api/skills/{id}', { params: { path: { id } } }));
}

// Raw requests (multipart, file bodies, downloads): the typed client is JSON-only.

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

/** `references/style.md` → `references/style.md` with each segment encoded. */
export function encodeSkillPath(path: string): string {
	return path.split('/').map(encodeURIComponent).join('/');
}

function upload(file: File): FormData {
	const form = new FormData();
	form.append('file', file);
	return form;
}

/** Validates an archive without storing it (the import dialog shows the full SKILL.md first, spec 12 §8). */
export async function previewSkill(file: File): Promise<SkillPreview> {
	return (await (
		await send('/api/skills/preview', { method: 'POST', body: upload(file) })
	).json()) as SkillPreview;
}

export async function importSkill(file: File, replace: boolean): Promise<SkillWithEtag> {
	const response = await send(`/api/skills/import${replace ? '?replace=true' : ''}`, {
		method: 'POST',
		body: upload(file)
	});
	return {
		skill: (await response.json()) as SkillDetail,
		etag: response.headers.get('ETag') ?? ''
	};
}

export async function readSkillFile(id: string, path: string): Promise<string> {
	return (await send(`/api/skills/${id}/files/${encodeSkillPath(path)}`)).text();
}

export async function saveSkillFile(
	id: string,
	etag: string,
	path: string,
	content: string
): Promise<SkillWithEtag> {
	const response = await send(`/api/skills/${id}/files/${encodeSkillPath(path)}`, {
		method: 'PUT',
		headers: { 'If-Match': etag, 'Content-Type': 'text/plain; charset=utf-8' },
		body: content
	});
	return {
		skill: (await response.json()) as SkillDetail,
		etag: response.headers.get('ETag') ?? ''
	};
}

export async function deleteSkillFile(
	id: string,
	etag: string,
	path: string
): Promise<SkillWithEtag> {
	const response = await send(`/api/skills/${id}/files/${encodeSkillPath(path)}`, {
		method: 'DELETE',
		headers: { 'If-Match': etag }
	});
	return {
		skill: (await response.json()) as SkillDetail,
		etag: response.headers.get('ETag') ?? ''
	};
}

export async function exportSkill(id: string): Promise<{ blob: Blob; fileName: string }> {
	const response = await send(`/api/skills/${id}/export`);
	const fileName =
		/filename="?([^";]+)"?/.exec(response.headers.get('Content-Disposition') ?? '')?.[1] ??
		'skill.zip';
	return { blob: await response.blob(), fileName };
}

/** The Markdown body of a SKILL.md, without its YAML frontmatter (for the rendered preview). */
export function skillBody(skillMd: string): string {
	const match = /^---\r?\n[\s\S]*?\r?\n---\r?\n?/.exec(skillMd);
	return match ? skillMd.slice(match[0].length) : skillMd;
}

/** Files as a sorted tree listing: folders first at each level, e.g. `references/` before `SKILL.md`. */
export function fileTree(
	files: SkillFile[]
): { path: string; name: string; depth: number; file: SkillFile | null }[] {
	const rows: { path: string; name: string; depth: number; file: SkillFile | null }[] = [];
	const seen = new Set<string>();
	const sorted = [...files].sort((a, b) => {
		const pa = a.path.split('/');
		const pb = b.path.split('/');
		for (let i = 0; i < Math.min(pa.length, pb.length); i++) {
			const aDir = i < pa.length - 1;
			const bDir = i < pb.length - 1;
			if (pa[i] !== pb[i]) {
				if (aDir !== bDir) return aDir ? -1 : 1;
				return pa[i] < pb[i] ? -1 : 1;
			}
		}
		return pa.length - pb.length;
	});
	for (const file of sorted) {
		const parts = file.path.split('/');
		for (let i = 0; i < parts.length - 1; i++) {
			const folder = parts.slice(0, i + 1).join('/') + '/';
			if (!seen.has(folder)) {
				seen.add(folder);
				rows.push({ path: folder, name: parts[i] + '/', depth: i, file: null });
			}
		}
		rows.push({ path: file.path, name: parts[parts.length - 1], depth: parts.length - 1, file });
	}
	return rows;
}
