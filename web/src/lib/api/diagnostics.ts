import { api, unwrap, type Schemas } from './client.ts';
import { toApiError } from './errors.ts';
import { saveBlob } from './sandboxes.ts';

// Diagnostics (spec 18 §5.3, OB-06) and durable task diagnostics (spec 07 §7, DH-12).

export type Diagnostics = Schemas['DiagnosticsDto'];
export type DurableTask = Schemas['DurableTaskDto'];
export type DurableTaskStatus = Schemas['DurableTaskStatus'];

export const queryKeys = {
	overview: ['diagnostics', 'overview'] as const,
	tasks: ['diagnostics', 'tasks'] as const
};

export function getDiagnostics(): Promise<Diagnostics> {
	return unwrap(api.GET('/api/diagnostics'));
}

/** The file name from `Content-Disposition` (`filename=` or `filename*=UTF-8''`), if any. */
export function dispositionFileName(header: string | null): string | null {
	if (!header) return null;
	const star = /filename\*=UTF-8''([^;]+)/i.exec(header);
	if (star) return decodeURIComponent(star[1].trim());
	const plain = /filename="?([^";]+)"?/i.exec(header);
	return plain ? plain[1].trim() : null;
}

/**
 * Saves the diagnostics bundle (logs of the last 24 h and the diagnostics, secrets redacted). Throws `ApiError`
 * `reauthentication_required` unless the password was confirmed in the last 10 minutes (D35).
 */
export async function downloadDiagnosticsBundle(): Promise<void> {
	const result = await api.GET('/api/diagnostics/bundle', { parseAs: 'blob' });
	if (!result.response.ok || !(result.data instanceof Blob)) {
		throw toApiError(result.response.status, result.error, result.response.statusText);
	}
	const name =
		dispositionFileName(result.response.headers.get('Content-Disposition')) ??
		'otomo-diagnostics.zip';
	saveBlob(result.data, name);
}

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
