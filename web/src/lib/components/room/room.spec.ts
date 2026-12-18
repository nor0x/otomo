import { describe, expect, it } from 'vitest';
import type { InputRequest } from '#lib/api/inputs.ts';
import {
	delegationsFromRuns,
	elapsed,
	groupAgents,
	groupOf,
	partOfDay,
	pendingByAgent,
	type RoomAgentState
} from './room.ts';

const agent = (over: Partial<RoomAgentState> = {}): RoomAgentState => ({
	id: 'a',
	enabled: true,
	status: 'Idle',
	activeRunCount: 0,
	pendingInputCount: 0,
	...over
});

describe('the room', () => {
	it('puts each agent in its group (spec 23 §7.2)', () => {
		expect(groupOf(agent())).toBe('around');
		expect(groupOf(agent({ status: 'Running', activeRunCount: 1 }))).toBe('working');
		expect(groupOf(agent({ status: 'WaitingForInput', pendingInputCount: 1 }))).toBe('needs');
		expect(groupOf(agent({ status: 'Running', pendingInputCount: 2 }))).toBe('needs');
		expect(groupOf(agent({ status: 'Error' }))).toBe('needs');
		expect(groupOf(agent({ enabled: false, status: 'Disabled' }))).toBe('resting');
		expect(groupOf(agent({ enabled: false, status: 'Disabled', pendingInputCount: 1 }))).toBe(
			'needs'
		);
	});

	it('keeps the given order within a group', () => {
		const groups = groupAgents([
			agent({ id: 'c' }),
			agent({ id: 'r', status: 'Running', activeRunCount: 1 }),
			agent({ id: 'a' })
		]);
		expect(groups.around.map((a) => a.id)).toEqual(['c', 'a']);
		expect(groups.working.map((a) => a.id)).toEqual(['r']);
		expect(groups.needs).toEqual([]);
	});

	it('lists pending requests per agent, oldest first', () => {
		const request = (id: string, agentId: string, createdAt: string, status = 'Pending') =>
			({ id, agentId, createdAt, status }) as InputRequest;
		const byAgent = pendingByAgent([
			request('2', 'a', '2026-01-01T10:00:00Z'),
			request('1', 'a', '2026-01-01T09:00:00Z'),
			request('3', 'b', '2026-01-01T09:00:00Z', 'Answered'),
			request('4', 'c', '2026-01-01T09:00:00Z')
		]);
		expect(byAgent.get('a')?.map((r) => r.id)).toEqual(['1', '2']);
		expect(byAgent.has('b')).toBe(false);
		expect(byAgent.get('c')).toHaveLength(1);
	});

	it('shows the elapsed time and the part of the day', () => {
		const start = '2026-01-01T10:00:00Z';
		expect(elapsed(start, Date.parse(start) + 161_000)).toBe('2:41');
		expect(elapsed(start, Date.parse(start) + 3_725_000)).toBe('1:02:05');
		expect(elapsed(start, Date.parse(start) - 5000)).toBe('0:00');
		expect(partOfDay(8)).toBe('morning');
		expect(partOfDay(14)).toBe('afternoon');
		expect(partOfDay(20)).toBe('evening');
		expect(partOfDay(2)).toBe('evening');
	});

	it('finds delegations in the running runs', () => {
		const runs = [
			{ id: 'r1', agentId: 'lead' },
			{ id: 'r2', agentId: 'helper', parentRunId: 'r1' },
			{ id: 'r3', agentId: 'other', parentRunId: 'gone' },
			{ id: 'r4', agentId: 'lead', parentRunId: 'r1' }
		];
		const delegates = delegationsFromRuns(runs);
		expect(delegates.get('lead')).toEqual(['helper']);
		expect(delegates.size).toBe(1);
	});
});
