import { afterEach, describe, expect, it } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { flushSync } from 'svelte';
import AppLogo from '#lib/components/shell/app-logo.svelte';
import { Avatomo } from './avatomo.ts';
import { drawLogo, logo } from './logo.svelte.ts';
import { logoFaces, logoSVG } from '../../../../avatomo/brand/logo-svg.mjs';
import inkFile from '../../../../avatomo/brand/otomo-logo-ink.svg?raw';

/** A repeatable stand-in for Math.random. */
function seeded(seed = 1): () => number {
	let s = seed;
	return () => {
		s = (s * 16807) % 2147483647;
		return s / 2147483647;
	};
}

describe('otomo logo', () => {
	afterEach(() => logo.reset());

	it('draws the brand faces as in the logo file', () => {
		expect(logo.faces).toEqual(logoFaces);
		expect(logoSVG(Avatomo, { ink: '#26222e' }).svg + '\n').toBe(inkFile);
	});

	it('shuffles to three different rounded faces with two eyes', () => {
		logo.shuffle(seeded());
		const seeds = logo.faces.map((face) => face.seed);
		expect(new Set(seeds).size).toBe(3);
		for (const seed of seeds) {
			const traits = Avatomo.traits(seed) as unknown as {
				shape: { family: string };
				face: { cyclops?: boolean };
			};
			expect(['round', 'gumdrop', 'bean', 'lumpy']).toContain(traits.shape.family);
			expect(traits.face.cyclops).toBeFalsy();
		}
		logo.shuffle(seeded());
		expect(logo.faces.map((face) => face.seed)).toEqual(seeds);
		logo.shuffle(seeded(2));
		expect(logo.faces.map((face) => face.seed)).not.toEqual(seeds);
	});

	it('keeps its height for any faces', () => {
		const brand = drawLogo();
		logo.shuffle(seeded(3));
		const shuffled = drawLogo();
		expect(shuffled.height).toBe(brand.height);
		expect(shuffled.svg).not.toBe(brand.svg);
	});

	it('paints in the current color with IDs of its own', () => {
		const { svg } = drawLogo({ ink: 'currentColor', id: 'x1' });
		expect(svg).toContain('stroke="currentColor"');
		expect(svg).toContain('mask="url(#x1-o0-lines)"');
		expect(svg).not.toContain('#26222e');
	});

	it('gives each logo IDs of its own that all its references resolve to', () => {
		// The same face twice on a page shares avatomo's IDs unless the logo scopes them; a reference then resolves to
		// the first copy, and one in a hidden logo leaves the visible faces unclipped.
		const ids = (svg: string) => [...svg.matchAll(/\bid="([^"]+)"/g)].map((m) => m[1]);
		const refs = (svg: string) => [...svg.matchAll(/(?:url\(#|href="#)([^)"]+)/g)].map((m) => m[1]);
		const a = drawLogo({ id: 'rail' }).svg;
		const b = drawLogo({ id: 'top' }).svg;
		expect(ids(a).filter((id) => ids(b).includes(id))).toEqual([]);
		expect(new Set(ids(a)).size).toBe(ids(a).length);
		expect(refs(a).length).toBeGreaterThan(0);
		for (const ref of refs(a)) expect(ids(a)).toContain(ref);
	});

	it('shows new faces in every logo on a shuffle', async () => {
		await render(AppLogo, { height: 22 });
		await render(AppLogo, { height: 20 });
		const faces = () =>
			[...document.querySelectorAll('[data-testid="app-logo"]')].map((el) =>
				el.getAttribute('data-faces')
			);
		expect(faces()).toEqual([
			logoFaces.map((f) => f.seed).join(' '),
			logoFaces.map((f) => f.seed).join(' ')
		]);
		logo.shuffle(seeded(4));
		flushSync();
		const [first, second] = faces();
		expect(first).toBe(second);
		expect(first).toBe(logo.faces.map((f) => f.seed).join(' '));
		// Each logo's mask IDs are its own.
		const ids = [...document.querySelectorAll('[data-testid="app-logo"] mask')].map((m) => m.id);
		expect(new Set(ids).size).toBe(ids.length);
	});
});
