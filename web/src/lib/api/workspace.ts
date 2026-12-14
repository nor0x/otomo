import { api, unwrap, type Schemas } from './client.ts';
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
