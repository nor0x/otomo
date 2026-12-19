import { describe, expect, it } from 'vitest';
import { barSpec, lineSpec, pieSpec, scatterSpec, seriesRows } from './charts.ts';

describe('OpenUI chart specs', () => {
	it('turns labels and series into rows, with non-numbers as null', () => {
		expect(seriesRows(['a', 'b'], [{ name: 's', values: [1, Number.NaN] }])).toEqual([
			{ label: 'a', series: 's', value: 1 },
			{ label: 'b', series: 's', value: null }
		]);
	});

	it('builds inline-data Vega-Lite specs only', () => {
		const specs = [
			barSpec(
				['a'],
				[
					{ name: 's', values: [1] },
					{ name: 't', values: [2] }
				],
				false,
				true
			),
			lineSpec(['a'], [{ name: 's', values: [1] }], true),
			pieSpec(['a'], [1], true),
			scatterSpec([{ x: 1, y: 2 }], 'X', 'Y')
		];
		for (const spec of specs) {
			expect(spec.data).toHaveProperty('values');
			expect(JSON.stringify(spec)).not.toMatch(/"url"|"expr"|"signal"/);
		}
		const bar = specs[0] as { encoding: Record<string, unknown> };
		expect(Object.keys(bar.encoding)).toEqual(['y', 'x', 'color', 'yOffset']);
	});
});
