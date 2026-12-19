import { describe, expect, it } from 'vitest';
import { contrastRatio, resolveVars, themeContrast, toRgb } from './contrast.ts';

describe('theme contrast', () => {
	it('reads the color formats the server accepts', () => {
		expect(toRgb('#ff0000')).toEqual([255, 0, 0]);
		expect(toRgb('rgb(0 128 0)')).toEqual([0, 128, 0]);
		expect(toRgb('white')).toEqual([255, 255, 255]);
		const oklch = toRgb('oklch(0.99 0 0)')!;
		expect(oklch[0]).toBeGreaterThan(245);
		expect(toRgb('not a color')).toBeNull();
	});

	it('resolves var() references with fallbacks', () => {
		expect(resolveVars('oklch(0.5 0.1 var(--hue))', { hue: '200' })).toBe('oklch(0.5 0.1 200)');
		expect(resolveVars('var(--a)', { a: 'var(--b)', b: 'red' })).toBe('red');
		expect(resolveVars('var(--missing, blue)', {})).toBe('blue');
		expect(resolveVars('var(--missing)', {})).toBeNull();
	});

	it('computes WCAG ratios', () => {
		expect(contrastRatio([0, 0, 0], [255, 255, 255])).toBeCloseTo(21, 1);
		expect(contrastRatio([119, 119, 119], [255, 255, 255])).toBeCloseTo(4.48, 1);
	});

	it('checks the pairs of each scheme, the defaults passing', () => {
		const defaults = themeContrast({ scheme: 'both', tokens: {} });
		expect(defaults).toHaveLength(8);
		expect(defaults.every((p) => p.passes)).toBe(true);

		const grey = themeContrast({
			scheme: 'light',
			tokens: { foreground: '#999999', background: '#ffffff' }
		});
		expect(grey).toHaveLength(4);
		const main = grey.find((p) => p.foreground === 'foreground')!;
		expect(main.passes).toBe(false);
		expect(main.ratio).toBeLessThan(4.5);
		// surface-foreground is var(--foreground): it fails with it.
		expect(grey.find((p) => p.foreground === 'surface-foreground')!.passes).toBe(false);

		const dark = themeContrast({ scheme: 'both', tokens: { dark: { background: '#eeeeee' } } });
		expect(dark.filter((p) => !p.passes).map((p) => `${p.scheme}:${p.foreground}`)).toEqual([
			'dark:foreground',
			'dark:muted-foreground'
		]);
	});
});
