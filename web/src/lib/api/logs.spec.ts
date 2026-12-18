import { describe, expect, it } from 'vitest';
import {
	appendOlder,
	logTime,
	maxRows,
	mergeNewer,
	propertiesText,
	type LogEvent
} from './logs.ts';
import { firstVisible } from '#lib/components/common/virtual.ts';

function event(id: number, overrides: Partial<LogEvent> = {}): LogEvent {
	return {
		id,
		timestamp: '2026-12-14T10:15:30.042Z',
		level: 'Information',
		category: 'Otomo.Test',
		message: `event ${id}`,
		exception: null,
		agentId: null,
		runId: null,
		sandboxId: null,
		traceId: null,
		properties: null,
		...overrides
	};
}

describe('log list merging', () => {
	it('puts newer events of a tail poll on top and keeps the list when nothing is new', () => {
		const rows = [event(5), event(4), event(3)];
		expect(mergeNewer(rows, [event(5), event(4)])).toBe(rows);
		expect(mergeNewer(rows, [event(7), event(6), event(5)]).map((e) => e.id)).toEqual([
			7, 6, 5, 4, 3
		]);
		expect(mergeNewer([], [event(2), event(1)]).map((e) => e.id)).toEqual([2, 1]);
	});

	it('caps the list and appends older pages without duplicates', () => {
		const many = Array.from({ length: maxRows }, (_, i) => event(maxRows + 10 - i));
		const merged = mergeNewer(many, [event(maxRows + 20)]);
		expect(merged).toHaveLength(maxRows);
		expect(merged[0].id).toBe(maxRows + 20);
		expect(appendOlder([event(9), event(8)], [event(8), event(7)]).map((e) => e.id)).toEqual([
			9, 8, 7
		]);
	});

	it('formats times and properties as text', () => {
		const local = new Date('2026-12-14T10:15:30.042Z');
		expect(logTime('2026-12-14T10:15:30.042Z')).toBe(
			`${String(local.getHours()).padStart(2, '0')}:${String(local.getMinutes()).padStart(2, '0')}:30.042`
		);
		expect(propertiesText(event(1))).toBeNull();
		expect(propertiesText(event(1, { properties: {} }))).toBeNull();
		expect(propertiesText(event(1, { properties: { tool: '<b>x</b>' } }))).toBe(
			'{\n  "tool": "<b>x</b>"\n}'
		);
	});
});

describe('firstVisible', () => {
	const offsets = [0, 30, 60, 160, 190]; // four rows, the third one expanded

	it('finds the row at a scroll position', () => {
		expect(firstVisible(offsets, 0)).toBe(0);
		expect(firstVisible(offsets, 29)).toBe(0);
		expect(firstVisible(offsets, 30)).toBe(1);
		expect(firstVisible(offsets, 100)).toBe(2);
		expect(firstVisible(offsets, 500)).toBe(3);
		expect(firstVisible([0], 0)).toBe(0);
	});
});
