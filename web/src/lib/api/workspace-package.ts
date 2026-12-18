import { authHeaders } from './agents.ts';
import { api, getConnection, type Schemas } from './client.ts';
import { readApiError, toApiError } from './errors.ts';
import { saveBlob } from './sandboxes.ts';

// Workspace configuration export and import (spec 20 §6.5). The package never holds secret values or webhook tokens.

export type WorkspaceImportResult = Schemas['WorkspaceImportResultDto'];
export type WorkspaceImportItem = Schemas['WorkspaceImportItemDto'];
export type WorkspaceImportAction = Schemas['WorkspaceImportAction'];

/** Downloads the configuration package. */
export async function exportWorkspace(): Promise<void> {
	const result = await api.GET('/api/workspace/export', { parseAs: 'blob' });
	if (!result.response.ok || !(result.data instanceof Blob)) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	const disposition = result.response.headers.get('Content-Disposition') ?? '';
	saveBlob(result.data, /filename="?([^";]+)"?/.exec(disposition)?.[1] ?? 'otomo-workspace.zip');
}

/** Imports a package; `dryRun` only reports what would happen, `overwrite` updates items that exist by name. */
export async function importWorkspace(
	file: File,
	options: { dryRun: boolean; overwrite: boolean }
): Promise<WorkspaceImportResult> {
	const connection = getConnection();
	const form = new FormData();
	form.append('package', file);
	const query = new URLSearchParams({
		dryRun: String(options.dryRun),
		overwrite: String(options.overwrite)
	});
	const response = await fetch(`${connection.baseUrl}/api/workspace/import?${query}`, {
		method: 'POST',
		body: form,
		headers: authHeaders(),
		credentials: connection.token ? 'omit' : 'include'
	});
	if (!response.ok) throw await readApiError(response);
	return (await response.json()) as WorkspaceImportResult;
}
