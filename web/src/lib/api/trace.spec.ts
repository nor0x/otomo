import { describe, expect, it } from 'vitest';
import {
	argumentsText,
	isRunOpen,
	layoutBars,
	minBarPercent,
	type RunTrace,
	type TraceItem
} from './trace.ts';

const t0 = Date.parse('2026-12-14T10:00:00Z');
const at = (ms: number) => new Date(t0 + ms).toISOString();

function item(
	id: string,
	start: number | null,
	end: number | null,
	overrides: Partial<TraceItem> = {}
): TraceItem {
	return {
		id,
		kind: 'Step',
		parentId: null,
		depth: 0,
		label: id,
		startedAt: start === null ? null : at(start),
		endedAt: end === null ? null : at(end),
		durationMs: start === null ? null : (end ?? start) - start,
		status: null,
		stepIndex: 0,
		modelCall: null,
		toolCall: null,
		input: null,
		restart: null,
		error: null,
		...overrides
	};
}

function trace(items: TraceItem[], completedAt: number | null): RunTrace {
	return {
		run: {
			id: 'r',
			agentId: 'a',
			threadId: 't',
			createdAt: at(0),
			startedAt: at(0),
			completedAt: completedAt === null ? null : at(completedAt),
			status: completedAt === null ? 'Running' : 'Completed'
		} as RunTrace['run'],
		agentName: 'Agent',
		threadTitle: null,
		traceId: null,
		items,
		totals: {} as RunTrace['totals']
	};
}

describe('layoutBars', () => {
	it('places rows on the run span', () => {
		const { bars, spanMs } = layoutBars(
			trace([item('a', 0, 2000), item('b', 2000, 10_000), item('c', null, null)], 10_000),
			new Date(t0 + 60_000)
		);
		expect(spanMs).toBe(10_000);
		expect(bars[0]).toEqual({ left: 0, width: 20, open: false });
		expect(bars[1]).toEqual({ left: 20, width: 80, open: false });
		expect(bars[2]).toBeNull();
	});

	it('runs open rows up to now and keeps tiny rows visible', () => {
		const { bars, spanMs } = layoutBars(
			trace([item('a', 0, 1), item('b', 5000, null)], null),
			new Date(t0 + 20_000)
		);
		expect(spanMs).toBe(20_000);
		expect(bars[0]?.width).toBe(minBarPercent);
		expect(bars[1]).toEqual({ left: 25, width: 75, open: true });
	});
});

describe('trace helpers', () => {
	it('tells open runs and renders arguments as text', () => {
		expect(isRunOpen('Running')).toBe(true);
		expect(isRunOpen('WaitingForInput')).toBe(true);
		expect(isRunOpen('Completed')).toBe(false);
		expect(isRunOpen('Interrupted')).toBe(false);
		const call = item('x', 0, 1, {
			kind: 'ToolCall',
			toolCall: { arguments: { path: '<script>' } } as TraceItem['toolCall']
		});
		expect(argumentsText(call)).toBe('{\n  "path": "<script>"\n}');
		expect(argumentsText(item('y', 0, 1))).toBeNull();
	});
});
