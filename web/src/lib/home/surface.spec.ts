import { describe, expect, it } from 'vitest';
import type { ResolvedTheme } from '#lib/api/home.ts';
import { surfaceTheme } from './surface.ts';
import { fontStacks } from './tokens.ts';

const asset = (c: string) => `/api/home/assets/${c.repeat(64)}`;

const theme = (overrides: Partial<ResolvedTheme>): ResolvedTheme => ({
	ref: 'a/b#t',
	title: 'T',
	scheme: 'both',
	light: { background: '#fff' },
	dark: { background: '#000' },
	background: null,
	fonts: [],
	appWide: false,
	...overrides
});

describe('the surface theme', () => {
	it('is empty without a theme', () => {
		expect(surfaceTheme(null, true)).toMatchObject({
			scheme: null,
			properties: [],
			background: null,
			fontFaces: ''
		});
	});

	it('follows the app mode for both schemes and pins a single scheme', () => {
		expect(surfaceTheme(theme({}), false).properties).toEqual([['--background', '#fff']]);
		expect(surfaceTheme(theme({}), true).properties).toEqual([['--background', '#000']]);
		const dark = surfaceTheme(theme({ scheme: 'dark', light: null }), false);
		expect(dark.scheme).toBe('dark');
		expect(dark.properties).toEqual([['--background', '#000']]);
	});

	it('declares pack fonts and marks the font tokens it sets', () => {
		const family = 'home-font-0123456789ab';
		const applied = surfaceTheme(
			theme({
				light: { 'font-body': family, 'font-heading': 'system-serif' },
				fonts: [
					{ family, url: asset('a') },
					{ family: 'evil"; } body { color: red', url: asset('b') },
					{ family: 'home-font-ffffffffffff', url: 'https://evil.example/x.woff2' }
				]
			}),
			false
		);
		expect(applied.fonts).toEqual({ body: true, heading: true, mono: false });
		expect(applied.fontFaces).toBe(
			`@font-face { font-family: "${family}"; src: url("${asset('a')}") format("woff2"); font-display: swap; }`
		);
		expect(applied.properties).toContainEqual(['--home-font-heading', fontStacks['system-serif']]);
	});

	it('layers the background image over its overlay color', () => {
		expect(
			surfaceTheme(
				theme({
					background: {
						image: asset('c'),
						size: 'cover',
						position: 'bottom',
						repeat: false,
						overlay: '#0008'
					}
				}),
				false
			).background
		).toBe(
			`linear-gradient(#0008, #0008), url("${asset('c')}") bottom / cover no-repeat var(--background)`
		);
		expect(
			surfaceTheme(
				theme({
					background: {
						image: 'https://evil.example/x.png',
						size: null,
						position: null,
						repeat: false,
						overlay: null
					}
				}),
				false
			).background
		).toBeNull();
	});
});
