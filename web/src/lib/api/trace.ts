import { api, unwrap, type Schemas } from './client.ts';

// The run trace (spec 18 §5.3, §7): the waterfall of a run's steps, model calls, tool calls, waits, restarts and errors.

export type RunTrace = Schemas['RunTraceDto'];
export type TraceItem = Schemas['TraceItemDto'];
export type TraceItemKind = Schemas['TraceItemKind'];
export type RunSummary = Schemas['RunDto'];
type RunStatus = Schemas['RunStatus'];

export const traceQueryKeys = {
	trace: (runId: string) => ['runs', runId, 'trace'] as const,
	threadRuns: (agentId: string, threadId: string) => ['runs', 'thread', agentId, threadId] as const
};

/** Open runs change; their trace is polled at this interval. */
export const tracePollMs = 2000;

export function getRunTrace(runId: string): Promise<RunTrace> {
	return unwrap(api.GET('/api/runs/{id}/trace', { params: { path: { id: runId } } }));
}

/** The thread's runs, newest first (the last 50 are enough for the chat's trace panel). */
export async function listThreadRuns(agentId: string, threadId: string): Promise<RunSummary[]> {
	const page = await unwrap(
		api.GET('/api/agents/{agentId}/runs', {
			params: { path: { agentId }, query: { threadId, limit: 50 } }
		})
	);
	return page.items;
}

/** A page of the agent's runs, newest first (its Activity tab, spec 23 §7.3). */
export function listAgentRuns(
	agentId: string,
	cursor?: string,
	limit = 50
): Promise<Schemas['CursorPageOfRunDto']> {
	return unwrap(
		api.GET('/api/agents/{agentId}/runs', {
			params: { path: { agentId }, query: { cursor, limit } }
		})
	);
}

const terminal: RunStatus[] = ['Completed', 'Failed', 'Cancelled', 'Interrupted'];
export function isRunOpen(status: RunStatus): boolean {
	return !terminal.includes(status);
}

/** A bar of the waterfall in percent of the run's span; a row without a time gets none. */
export interface TraceBar {
	left: number;
	width: number;
	/** Still running: the bar ends at "now". */
	open: boolean;
}

/** Bars narrower than this are drawn at this width so they stay visible and hoverable. */
export const minBarPercent = 0.6;

/**
 * Places every row on the run's time axis: from the run's start (or the first row) to its end (or `now` while it is
 * open). Rows without a start get no bar; open rows end at `now`.
 */
export function layoutBars(
	trace: RunTrace,
	now: Date
): { bars: (TraceBar | null)[]; spanMs: number } {
	const run = trace.run;
	const times = trace.items
		.flatMap((i) => [i.startedAt, i.endedAt])
		.filter((v): v is string => !!v)
		.map((v) => Date.parse(v));
	const runStart = Date.parse(run.startedAt ?? run.createdAt);
	const origin = Math.min(runStart, ...times);
	const end = run.completedAt
		? Math.max(Date.parse(run.completedAt), ...times)
		: Math.max(now.getTime(), ...times);
	const spanMs = Math.max(1, end - origin);
	const bars = trace.items.map((item): TraceBar | null => {
		if (!item.startedAt) return null;
		const start = Date.parse(item.startedAt);
		const open = !item.endedAt;
		const stop = item.endedAt ? Date.parse(item.endedAt) : end;
		const left = ((start - origin) / spanMs) * 100;
		const width = Math.max(minBarPercent, ((stop - start) / spanMs) * 100);
		return { left: Math.min(left, 100 - minBarPercent), width: Math.min(width, 100 - left), open };
	});
	return { bars, spanMs };
}

/** Kinds shown as bars, in legend (and color) order. */
export const barKinds: TraceItemKind[] = ['Step', 'ModelCall', 'ToolCall', 'InputRequest'];

/** The tool call's arguments as indented JSON text (rendered as text, never HTML). */
export function argumentsText(item: TraceItem): string | null {
	const args = item.toolCall?.arguments;
	if (args === null || args === undefined) return null;
	return JSON.stringify(args, null, 2);
}
