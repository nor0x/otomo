// Vega-Lite specs for the chart components (spec 27 §4.3). The model gives labels and numbers; the spec is built
// here, so programs never write Vega expressions (VegaLite is the one escape hatch, with the Chart renderer's limits).

type Spec = Record<string, unknown>;

const base = (values: Record<string, unknown>[]): Spec => ({
	$schema: 'https://vega.github.io/schema/vega-lite/v6.json',
	width: 'container',
	height: 220,
	autosize: { type: 'fit', contains: 'padding' },
	background: null,
	data: { values }
});

const finite = (n: unknown): number | null =>
	typeof n === 'number' && Number.isFinite(n) ? n : null;

export interface SeriesData {
	name: string;
	values: number[];
}

/** One row per label and series. */
export function seriesRows(labels: string[], series: SeriesData[]): Record<string, unknown>[] {
	const rows: Record<string, unknown>[] = [];
	for (const s of series)
		labels.forEach((label, i) => rows.push({ label, series: s.name, value: finite(s.values[i]) }));
	return rows;
}

export function barSpec(
	labels: string[],
	series: SeriesData[],
	stacked = false,
	horizontal = false
): Spec {
	const many = series.length > 1;
	const category = { field: 'label', type: 'nominal', sort: null, title: null };
	const value = {
		field: 'value',
		type: 'quantitative',
		title: null,
		stack: stacked ? 'zero' : null
	};
	return {
		...base(seriesRows(labels, series)),
		mark: { type: 'bar', tooltip: true },
		encoding: {
			[horizontal ? 'y' : 'x']: category,
			[horizontal ? 'x' : 'y']: value,
			...(many ? { color: { field: 'series', type: 'nominal', title: null } } : {}),
			...(many && !stacked ? { [horizontal ? 'yOffset' : 'xOffset']: { field: 'series' } } : {})
		}
	};
}

export function lineSpec(labels: string[], series: SeriesData[], area = false): Spec {
	return {
		...base(seriesRows(labels, series)),
		mark: {
			type: area ? 'area' : 'line',
			point: !area,
			tooltip: true,
			...(area ? { opacity: 0.6 } : {})
		},
		encoding: {
			x: { field: 'label', type: 'ordinal', sort: null, title: null },
			y: { field: 'value', type: 'quantitative', title: null, ...(area ? { stack: null } : {}) },
			...(series.length > 1 ? { color: { field: 'series', type: 'nominal', title: null } } : {})
		}
	};
}

export function pieSpec(labels: string[], values: number[], donut = false): Spec {
	return {
		...base(labels.map((label, i) => ({ label, value: finite(values[i]) }))),
		mark: { type: 'arc', tooltip: true, ...(donut ? { innerRadius: 50 } : {}) },
		encoding: {
			theta: { field: 'value', type: 'quantitative' },
			color: { field: 'label', type: 'nominal', sort: null, title: null }
		}
	};
}

export function scatterSpec(
	points: { x: number; y: number; label?: string }[],
	xLabel?: string,
	yLabel?: string
): Spec {
	return {
		...base(points.map((p) => ({ x: finite(p.x), y: finite(p.y), label: p.label ?? '' }))),
		mark: { type: 'point', filled: true, tooltip: true },
		encoding: {
			x: { field: 'x', type: 'quantitative', title: xLabel ?? null },
			y: { field: 'y', type: 'quantitative', title: yLabel ?? null },
			tooltip: [{ field: 'label' }, { field: 'x' }, { field: 'y' }]
		}
	};
}
