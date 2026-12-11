import { describe, expect, it } from 'vitest';
import { taskWait, type DurableTask } from './diagnostics.ts';

function task(overrides: Partial<DurableTask>): DurableTask {
	return {
		id: '1',
		kind: 'otomo.run',
		kindVersion: 1,
		status: 'Pending',
		phase: 'start',
		conversationId: null,
		parentTaskId: null,
		restartCount: 0,
		wakeAt: null,
		cancelRequested: false,
		priority: 100,
		errorCode: null,
		errorMessage: null,
		createdAt: '2026-01-01T00:00:00Z',
		updatedAt: '2026-01-01T00:00:00Z',
		...overrides
	};
}

describe('taskWait', () => {
	it('describes what a task waits for', () => {
		expect(taskWait(task({ status: 'Pending' }))).toEqual({ kind: 'queued' });
		expect(taskWait(task({ status: 'Running' }))).toEqual({ kind: 'running' });
		expect(taskWait(task({ status: 'Sleeping' }))).toEqual({ kind: 'signal' });
		expect(taskWait(task({ status: 'Sleeping', wakeAt: '2026-01-02T00:00:00Z' }))).toEqual({
			kind: 'until',
			at: new Date('2026-01-02T00:00:00Z')
		});
	});

	it('shows a requested cancel first', () => {
		expect(taskWait(task({ status: 'Sleeping', cancelRequested: true }))).toEqual({
			kind: 'cancelling'
		});
	});
});
