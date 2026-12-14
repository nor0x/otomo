import { describe, expect, it } from 'vitest';
import { niceTicks, seriesColor } from '#lib/components/charts/chart.ts';
import { formatDuration, shortDay } from '#lib/components/usage/format.ts';
import {
	formatTokens,
	formatUsd,
	otherSeries,
	rangeBounds,
	reportDays,
	stackByDay,
	totalOf,
	type UsageReport,
	type UsageRow
} from './usage.ts';

const row = (key: string, series: string | null, costUsd: number, calls = 1): UsageRow => ({
	key,
	label: null,
	series,
	seriesLabel: series ? `Agent ${series}` : null,
	inputTokens: 100 * calls,
	outputTokens: 10 * calls,
	cachedInputTokens: 0,
	costUsd,
	calls
});

describe('usage helpers (spec 18 OB-05)', () => {
	it('sums rows', () => {
		expect(totalOf([row('2026-12-01', null, 0.5), row('2026-12-02', null, 0.25, 3)])).toEqual({
			costUsd: 0.75,
			inputTokens: 400,
			outputTokens: 40,
			calls: 4
		});
	});

	it('formats dollars, keeping two significant digits under a cent', () => {
		expect(formatUsd(0)).toBe('$0.00');
		expect(formatUsd(12.345)).toBe('$12.35');
		expect(formatUsd(0.00042)).toBe('$0.00042');
	});

	it('formats tokens in full under 10,000 and compact above', () => {
		expect(formatTokens(9_999)).toBe('9,999');
		expect(formatTokens(12_900)).toBe('12.9K');
		expect(formatTokens(4_200_000)).toBe('4.2M');
	});

	it('ends a range now and starts it the range before', () => {
		const now = Date.parse('2026-12-14T12:00:00Z');
		expect(rangeBounds('7d', now)).toEqual({
			from: '2026-12-07T12:00:00.000Z',
			to: '2026-12-14T12:00:00.000Z'
		});
	});

	it('lists the days of a report in order', () => {
		const report = {
			rows: [row('2026-12-02', 'a', 1), row('2026-12-01', 'b', 1), row('2026-12-02', 'b', 1)]
		} as UsageReport;
		expect(reportDays(report)).toEqual(['2026-12-01', '2026-12-02']);
	});

	it('stacks series by total, keeps empty days and folds the smallest into other', () => {
		const rows = [
			row('2026-12-01', 'a', 3),
			row('2026-12-01', 'b', 2),
			row('2026-12-03', 'c', 1),
			row('2026-12-03', 'd', 0.5),
			row('2026-12-03', 'a', 1)
		];
		const stacked = stackByDay(
			rows,
			['2026-12-01', '2026-12-02', '2026-12-03'],
			(r) => r.costUsd,
			3
		);
		expect(stacked.series).toEqual(['a', 'b', otherSeries]);
		expect(stacked.days.map((d) => d.total)).toEqual([5, 0, 2.5]);
		expect(stacked.days[2].segments).toEqual([
			{ series: 'a', value: 1 },
			{ series: otherSeries, value: 1.5 }
		]);
		expect(stacked.labels.a).toBe('Agent a');
		expect(stacked.max).toBe(5);
	});
});

describe('chart helpers', () => {
	it('makes clean ticks that reach the maximum', () => {
		expect(niceTicks(0)).toEqual([0]);
		expect(niceTicks(9)).toEqual([0, 2.5, 5, 7.5, 10]);
		expect(niceTicks(0.0042)).toEqual([0, 0.002, 0.004, 0.006]);
		expect(niceTicks(1200, 2)).toEqual([0, 1000, 2000]);
	});

	it('assigns series colors in order and gray to other', () => {
		expect(seriesColor(0)).toBe('var(--chart-1)');
		expect(seriesColor(7)).toBe('var(--chart-8)');
		expect(seriesColor(8)).toBe('var(--chart-other)');
		expect(seriesColor(1, true)).toBe('var(--chart-other)');
	});

	it('formats days and durations', () => {
		expect(shortDay('2026-12-09')).toMatch(/9/);
		expect(shortDay('garbage')).toBe('garbage');
		expect(formatDuration(320)).toBe('320 ms');
		expect(formatDuration(4_200)).toBe('4.2 s');
		expect(formatDuration(185_000)).toBe('3 min 5 s');
		expect(formatDuration(7_440_000)).toBe('2 h 4 min');
		expect(formatDuration(null)).toBe('–');
	});
});
