import { api, unwrap, type Schemas } from './client.ts';
import { toApiError } from './errors.ts';
import type { Run } from './threads.ts';

/** The overview's one call (spec 17 §4): agents, running runs, inbox count, next job runs and the sandbox engine. */
export type WorkspaceStatus = Schemas['WorkspaceStatusDto'];
export type JobNextRun = Schemas['JobNextRunDto'];

export const workspaceQueryKeys = {
	status: ['workspace', 'status'] as const
};

export function getWorkspaceStatus(): Promise<WorkspaceStatus> {
	return unwrap(api.GET('/api/workspace/status'));
}

/** The running runs of one agent, oldest first (what "stop all runs" cancels). */
export function runsOfAgent(runs: readonly Run[], agentId: string): Run[] {
	return runs
		.filter((run) => run.agentId === agentId)
		.sort((a, b) => a.createdAt.localeCompare(b.createdAt));
}

// ── Workspace settings (spec 20 §4.2, ST-01) ───────────────────────────────────────────────────

export type Workspace = Schemas['WorkspaceDto'];
export type WorkspaceSettings = Schemas['WorkspaceSettings'];
export type WorkspaceRequest = Schemas['WorkspaceRequest'];

export interface WorkspaceWithEtag {
	workspace: Workspace;
	etag: string;
}

export const workspaceSettingsKey = ['workspace', 'settings'] as const;

function withEtag(result: {
	data?: unknown;
	error?: unknown;
	response: Response;
}): WorkspaceWithEtag {
	if (!result.response.ok || !result.data) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	return { workspace: result.data as Workspace, etag: result.response.headers.get('ETag') ?? '' };
}

export async function getWorkspace(): Promise<WorkspaceWithEtag> {
	return withEtag(await api.GET('/api/workspace'));
}

export async function updateWorkspace(
	etag: string,
	body: WorkspaceRequest
): Promise<WorkspaceWithEtag> {
	return withEtag(await api.PUT('/api/workspace', { headers: { 'If-Match': etag }, body }));
}

/** IANA zones the browser knows, for the time zone field's suggestions. */
export function timeZoneNames(): string[] {
	try {
		return Intl.supportedValuesOf('timeZone');
	} catch {
		return [];
	}
}
