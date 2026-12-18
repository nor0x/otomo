// Shared helpers of the chart components (dataviz conventions, spec 18 §7).

/** The chart color of a series by its position, in the fixed order; the fold-in "other" series is gray. */
export function seriesColor(index: number, other = false): string {
	return other || index >= 8 ? 'var(--chart-other)' : `var(--chart-${index + 1})`;
}

/** Clean axis ticks from 0 to at least `max` (about four steps of 1, 2 or 5 × 10ⁿ). */
export function niceTicks(max: number, count = 4): number[] {
	if (!(max > 0)) return [0];
	const raw = max / count;
	const magnitude = 10 ** Math.floor(Math.log10(raw));
	const step = [1, 2, 2.5, 5, 10].map((m) => m * magnitude).find((s) => s >= raw) ?? raw;
	const ticks: number[] = [];
	for (let v = 0; v < max + step / 2; v += step) ticks.push(Number(v.toPrecision(12)));
	if (ticks[ticks.length - 1] < max)
		ticks.push(Number((ticks[ticks.length - 1] + step).toPrecision(12)));
	return ticks;
}
