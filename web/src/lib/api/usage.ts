import { numberFormat } from '#lib/i18n/format.ts';
import { api, unwrap, type Schemas } from './client.ts';

// Usage reports (spec 18 §5.3, OB-05): tokens and cost of model calls, by local day, agent, model or purpose.

export type UsageRow = Schemas['UsageRowDto'];
export type UsageReport = Schemas['UsageReportDto'];
export type UsageSummary = Schemas['UsageSummaryDto'];
export type UsageTotals = Schemas['UsageTotalsDto'];
export type UsageGroup = 'day' | 'agent' | 'model' | 'purpose' | 'source';

/** Usage of external CLI runs without an account or connection (`groupBy=source`). */
export const noSourceKey = 'none';

/** The ranges the dashboard widget and the usage page offer. */
export type UsagePeriod = '24h' | '7d' | '30d' | '90d';

/** The agent key of usage without an agent (knowledge embeddings, model tests). */
export const noAgentKey = 'none';

export const usageQueryKeys = {
	all: ['usage'] as const,
	summary: ['usage', 'summary'] as const,
	report: (
		range: UsagePeriod,
		groupBy: UsageGroup,
		splitBy: UsageGroup | null,
		agentId: string | null = null
	) => ['usage', 'report', range, groupBy, splitBy, agentId] as const
};

const rangeMs: Record<UsagePeriod, number> = {
	'24h': 24 * 3600_000,
	'7d': 7 * 24 * 3600_000,
	'30d': 30 * 24 * 3600_000,
	'90d': 90 * 24 * 3600_000
};

/** `[from, to)` ending now. Day ranges start at the server's local midnight bucket of their first day anyway. */
export function rangeBounds(
	range: UsagePeriod,
	now: number = Date.now()
): { from: string; to: string } {
	return { from: new Date(now - rangeMs[range]).toISOString(), to: new Date(now).toISOString() };
}

/** The usage report; `agentId` keeps one agent's usage only (its Activity tab, spec 23 §7.3). */
export function getUsage(
	range: UsagePeriod,
	groupBy: UsageGroup,
	splitBy: UsageGroup | null = null,
	now: number = Date.now(),
	agentId: string | null = null
): Promise<UsageReport> {
	const { from, to } = rangeBounds(range, now);
	return unwrap(
		api.GET('/api/usage', {
			params: {
				query: { from, to, groupBy, splitBy: splitBy ?? undefined, agentId: agentId ?? undefined }
			}
		})
	);
}

export function getUsageSummary(): Promise<UsageSummary> {
	return unwrap(api.GET('/api/usage/summary'));
}

/** Sums of a set of rows. */
export function totalOf(rows: readonly UsageRow[]): {
	costUsd: number;
	inputTokens: number;
	outputTokens: number;
	calls: number;
} {
	return rows.reduce(
		(sum, r) => ({
			costUsd: sum.costUsd + r.costUsd,
			inputTokens: sum.inputTokens + r.inputTokens,
			outputTokens: sum.outputTokens + r.outputTokens,
			calls: sum.calls + r.calls
		}),
		{ costUsd: 0, inputTokens: 0, outputTokens: 0, calls: 0 }
	);
}

const usd = numberFormat({ style: 'currency', currency: 'USD' });
const usdSmall = numberFormat({
	style: 'currency',
	currency: 'USD',
	maximumSignificantDigits: 2
});

/** `$12.34`; amounts under a cent keep two significant digits (`$0.0042`), zero is `$0.00`. */
export function formatUsd(value: number): string {
	if (value > 0 && value < 0.01) return usdSmall.format(value);
	return usd.format(value);
}

const compact = numberFormat({ notation: 'compact', maximumFractionDigits: 1 });
const full = numberFormat();

/** Token counts: in full under 10,000, compact above (12.9K, 4.2M). */
export function formatTokens(value: number): string {
	return Math.abs(value) < 10_000 ? full.format(value) : compact.format(value);
}

/** One stacked column per day: the series of the report in a fixed order (by total cost, largest first). */
export interface StackedDay {
	day: string;
	total: number;
	segments: { series: string; value: number }[];
}

export interface Stacked {
	days: StackedDay[];
	/** Series keys by total, largest first; past `maxSeries` the rest fold into `other`. */
	series: string[];
	labels: Record<string, string | null>;
	max: number;
}

export const otherSeries = '__other';

/**
 * Turns a `groupBy=day&splitBy=…` report into stacked columns of `measure`. Series beyond `maxSeries` fold into
 * {@link otherSeries}, so colors never cycle (dataviz: a 9th series is never a generated hue). Days without usage stay
 * as empty columns between `days` (the full list of days of the range).
 */
export function stackByDay(
	rows: readonly UsageRow[],
	days: readonly string[],
	measure: (row: UsageRow) => number,
	maxSeries = 6
): Stacked {
	const totals = new Map<string, number>();
	const labels: Record<string, string | null> = {};
	for (const row of rows) {
		const key = row.series ?? noAgentKey;
		totals.set(key, (totals.get(key) ?? 0) + measure(row));
		labels[key] = row.seriesLabel;
	}
	const ordered = [...totals.entries()]
		.filter(([, v]) => v > 0)
		.sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))
		.map(([k]) => k);
	const kept = ordered.length > maxSeries ? ordered.slice(0, maxSeries - 1) : ordered;
	const series = ordered.length > kept.length ? [...kept, otherSeries] : kept;
	const byDay = new Map<string, Map<string, number>>();
	for (const row of rows) {
		const key = row.series ?? noAgentKey;
		const target = kept.includes(key) ? key : otherSeries;
		const day = byDay.get(row.key) ?? new Map<string, number>();
		day.set(target, (day.get(target) ?? 0) + measure(row));
		byDay.set(row.key, day);
	}
	const result = days.map((day) => {
		const values = byDay.get(day);
		const segments = series
			.map((s) => ({ series: s, value: values?.get(s) ?? 0 }))
			.filter((s) => s.value > 0);
		return { day, total: segments.reduce((sum, s) => sum + s.value, 0), segments };
	});
	return { days: result, series, labels, max: Math.max(0, ...result.map((d) => d.total)) };
}

/** The local dates (`yyyy-MM-dd`) of a `groupBy=day` report without a split, in order. */
export function reportDays(report: UsageReport): string[] {
	return [...new Set(report.rows.map((r) => r.key))].sort();
}
