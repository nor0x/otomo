import { api, unwrap, type Schemas } from './client.ts';

// Durable task diagnostics (spec 07 §7, DH-12).

export type DurableTask = Schemas['DurableTaskDto'];
export type DurableTaskStatus = Schemas['DurableTaskStatus'];

export const queryKeys = {
	tasks: ['diagnostics', 'tasks'] as const
};

/** What a task is waiting for, for the table: a wake time, a signal, or nothing. */
export type TaskWait =
	| { kind: 'running' }
	| { kind: 'queued' }
	| { kind: 'until'; at: Date }
	| { kind: 'signal' }
	| { kind: 'cancelling' };

export function taskWait(task: DurableTask): TaskWait {
	if (task.cancelRequested) return { kind: 'cancelling' };
	switch (task.status) {
		case 'Running':
			return { kind: 'running' };
		case 'Sleeping':
			return task.wakeAt ? { kind: 'until', at: new Date(task.wakeAt) } : { kind: 'signal' };
		default:
			return { kind: 'queued' };
	}
}

/** The open (non-terminal) tasks, oldest first, all pages. */
export async function listOpenTasks(): Promise<DurableTask[]> {
	const items: DurableTask[] = [];
	let cursor: string | undefined;
	do {
		const page = await unwrap(
			api.GET('/api/diagnostics/tasks', { params: { query: { cursor, limit: 200 } } })
		);
		items.push(...page.items);
		cursor = page.nextCursor ?? undefined;
	} while (cursor);
	return items;
}

export function cancelTask(id: string, reason?: string): Promise<unknown> {
	return unwrap(
		api.POST('/api/diagnostics/tasks/{id}/cancel', {
			params: { path: { id } },
			body: { reason: reason ?? null }
		})
	);
}
