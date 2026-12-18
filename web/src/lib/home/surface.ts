import type { ResolvedTheme } from '#lib/api/home.ts';
import { tokenProperties } from './tokens.ts';

// What the home surface applies for a theme (spec 26 §6.1): the scheme, the tokens as custom properties, the
// background, and `@font-face` rules for pack fonts. Built only from the server's resolved theme.

export interface SurfaceTheme {
	/** `light` or `dark` when the theme has one scheme: its defaults apply whatever the app's mode. */
	scheme: 'light' | 'dark' | null;
	properties: [string, string][];
	background: string | null;
	/** Which `--home-font-*` the theme sets (the surface's font rules apply only to those). */
	fonts: { body: boolean; heading: boolean; mono: boolean };
	fontFaces: string;
}

const familyPattern = /^home-font-[0-9a-f]{12}$/;
const assetUrlPattern = /^\/api\/home\/assets\/[0-9a-f]{64}$/;

export function surfaceTheme(theme: ResolvedTheme | null | undefined, dark: boolean): SurfaceTheme {
	if (!theme) {
		return {
			scheme: null,
			properties: [],
			background: null,
			fonts: { body: false, heading: false, mono: false },
			fontFaces: ''
		};
	}
	const scheme = theme.scheme === 'light' || theme.scheme === 'dark' ? theme.scheme : null;
	const values =
		scheme === 'light'
			? theme.light
			: scheme === 'dark'
				? theme.dark
				: dark
					? (theme.dark ?? theme.light)
					: (theme.light ?? theme.dark);
	const properties = tokenProperties(values);
	const set = new Set(properties.map(([name]) => name));
	return {
		scheme,
		properties,
		background: background(theme),
		fonts: {
			body: set.has('--home-font-body'),
			heading: set.has('--home-font-heading'),
			mono: set.has('--home-font-mono')
		},
		fontFaces: theme.fonts
			.filter((font) => familyPattern.test(font.family) && assetUrlPattern.test(font.url))
			.map(
				(font) =>
					`@font-face { font-family: "${font.family}"; src: url("${font.url}") format("woff2"); font-display: swap; }`
			)
			.join('\n')
	};
}

/** The `background` shorthand for the theme's background (image over overlay), or null. */
function background(theme: ResolvedTheme): string | null {
	const b = theme.background;
	if (!b) return null;
	const layers: string[] = [];
	if (b.overlay) layers.push(`linear-gradient(${b.overlay}, ${b.overlay})`);
	if (b.image && assetUrlPattern.test(b.image)) {
		const size = b.size === 'contain' || b.size === 'auto' ? b.size : 'cover';
		const position = b.position && /^[a-z0-9 %.-]{1,40}$/.test(b.position) ? b.position : 'center';
		layers.push(`url("${b.image}") ${position} / ${size} ${b.repeat ? 'repeat' : 'no-repeat'}`);
	}
	// The last layer carries the color, so the shorthand keeps the theme's background color under the image.
	return layers.length ? `${layers.join(', ')} var(--background)` : null;
}
