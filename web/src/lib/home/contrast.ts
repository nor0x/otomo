// Contrast of theme tokens (spec 26 §6.3, §6.7) for the theme editor's live badges: the same pairs, minimum and
// defaults as the server's HomeContrast. The browser parses the colors (hex, rgb, hsl, oklch, named), so every CSS
// color the server accepts works; `var(--token)` is resolved from the theme and the defaults first.

export const minimumContrast = 4.5;

export type Scheme = 'light' | 'dark';

/** Foreground and background token of each checked pair. */
export const contrastPairs = [
	['foreground', 'background'],
	['surface-foreground', 'surface'],
	['primary-foreground', 'primary'],
	['muted-foreground', 'background']
] as const;

/** The default theme's values of the checked tokens (`web/src/routes/layout.css`). */
export const contrastDefaults: Record<Scheme, Record<string, string>> = {
	light: {
		'accent-hue': '265',
		background: 'oklch(0.99 0 0)',
		foreground: 'oklch(0.2 0.01 var(--accent-hue))',
		'muted-foreground': 'oklch(0.5 0.015 var(--accent-hue))',
		surface: 'oklch(1 0 0)',
		'surface-foreground': 'var(--foreground)',
		primary: 'oklch(0.49 0.2 var(--accent-hue))',
		'primary-foreground': 'oklch(0.99 0 0)'
	},
	dark: {
		'accent-hue': '265',
		background: 'oklch(0.17 0.008 var(--accent-hue))',
		foreground: 'oklch(0.95 0.005 var(--accent-hue))',
		'muted-foreground': 'oklch(0.7 0.015 var(--accent-hue))',
		surface: 'oklch(0.2 0.01 var(--accent-hue))',
		'surface-foreground': 'var(--foreground)',
		primary: 'oklch(0.68 0.17 var(--accent-hue))',
		'primary-foreground': 'oklch(0.16 0.01 var(--accent-hue))'
	}
};

/** Replaces `var(--name)` (with an optional fallback) from `values`, a few levels deep. */
export function resolveVars(value: string, values: Record<string, string>): string | null {
	let current = value;
	for (let depth = 0; depth < 8 && current.includes('var('); depth++) {
		let missing = false;
		current = current.replace(
			/var\(\s*--([a-z][a-z0-9-]*)\s*(?:,\s*([^()]*))?\)/g,
			(_, name: string, fallback?: string) => {
				const next = values[name] ?? fallback;
				if (next === undefined) missing = true;
				return next ?? '';
			}
		);
		if (missing) return null;
	}
	return current.includes('var(') ? null : current;
}

let context: CanvasRenderingContext2D | null = null;

/** A CSS color as sRGB bytes, or null when the browser does not read it as a color. */
export function toRgb(color: string): [number, number, number] | null {
	context ??= Object.assign(document.createElement('canvas'), { width: 1, height: 1 }).getContext(
		'2d',
		{
			willReadFrequently: true
		}
	);
	if (!context) return null;
	// An invalid value leaves fillStyle unchanged: check with two different sentinels.
	for (const sentinel of ['#010203', '#040506']) {
		context.fillStyle = sentinel;
		context.fillStyle = color;
		if (context.fillStyle === sentinel) return null;
	}
	context.clearRect(0, 0, 1, 1);
	context.fillStyle = color;
	context.fillRect(0, 0, 1, 1);
	const [r, g, b, a] = context.getImageData(0, 0, 1, 1).data;
	if (a === 0) return null;
	return [r, g, b];
}

const channel = (value: number) => {
	const c = value / 255;
	return c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4;
};

const luminance = ([r, g, b]: [number, number, number]) =>
	0.2126 * channel(r) + 0.7152 * channel(g) + 0.0722 * channel(b);

/** The WCAG contrast ratio of two sRGB colors. */
export function contrastRatio(a: [number, number, number], b: [number, number, number]): number {
	const [light, dark] = [luminance(a), luminance(b)].sort((x, y) => y - x);
	return (light + 0.05) / (dark + 0.05);
}

export interface PairContrast {
	scheme: Scheme;
	foreground: string;
	background: string;
	/** Null when a color could not be read. */
	ratio: number | null;
	passes: boolean;
}

type TokenMap = Record<string, unknown>;

/** The theme's token values for a scheme: shared tokens, then the scheme's own, over the defaults. */
export function tokensFor(tokens: TokenMap, scheme: Scheme): Record<string, string> {
	const values: Record<string, string> = { ...contrastDefaults[scheme] };
	const own = tokens[scheme];
	for (const [name, value] of Object.entries(tokens)) {
		if (typeof value === 'string') values[name] = value;
	}
	if (own && typeof own === 'object') {
		for (const [name, value] of Object.entries(own as TokenMap)) {
			if (typeof value === 'string') values[name] = value;
		}
	}
	return values;
}

/** The checked pairs of every scheme the theme supports. */
export function themeContrast(theme: { scheme?: unknown; tokens?: unknown }): PairContrast[] {
	const tokens = (theme.tokens && typeof theme.tokens === 'object' ? theme.tokens : {}) as TokenMap;
	const schemes: Scheme[] =
		theme.scheme === 'light' ? ['light'] : theme.scheme === 'dark' ? ['dark'] : ['light', 'dark'];
	return schemes.flatMap((scheme) => {
		const values = tokensFor(tokens, scheme);
		return contrastPairs.map(([foreground, background]) => {
			const fg = resolveVars(values[foreground], values);
			const bg = resolveVars(values[background], values);
			const a = fg === null ? null : toRgb(fg);
			const b = bg === null ? null : toRgb(bg);
			const ratio = a && b ? contrastRatio(a, b) : null;
			return {
				scheme,
				foreground,
				background,
				ratio,
				passes: ratio !== null && ratio >= minimumContrast
			};
		});
	});
}
