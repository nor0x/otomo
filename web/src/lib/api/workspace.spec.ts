import { describe, expect, it } from 'vitest';
import type { Run } from './threads.ts';
import { runsOfAgent } from './workspace.ts';

const run = (id: string, agentId: string, createdAt: string): Run =>
	({ id, agentId, threadId: 't', status: 'Running', createdAt }) as Run;

describe('runsOfAgent', () => {
	it('returns one agent’s running runs, oldest first', () => {
		const runs = [
			run('r3', 'a', '2026-12-14T10:03:00Z'),
			run('r2', 'b', '2026-12-14T10:02:00Z'),
			run('r1', 'a', '2026-12-14T10:01:00Z')
		];
		expect(runsOfAgent(runs, 'a').map((r) => r.id)).toEqual(['r1', 'r3']);
		expect(runsOfAgent(runs, 'c')).toEqual([]);
		expect(runs.map((r) => r.id)).toEqual(['r3', 'r2', 'r1']);
	});
});
