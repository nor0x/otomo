import { createRawSnippet } from 'svelte';
import { describe, expect, it } from 'vitest';
import { render } from 'vitest-browser-svelte';
import type { ResolvedTheme } from '#lib/api/home.ts';
import '../../../routes/layout.css';
import HomeGrid from './home-grid.svelte';
import HomeSurface from './home-surface.svelte';
import { parseGridLayout } from '#lib/home/design.ts';

const theme: ResolvedTheme = {
	ref: 'local/local#neon',
	title: 'Neon',
	scheme: 'dark',
	light: null,
	dark: { background: 'rgb(18, 4, 40)', primary: '#ff2bd6', radius: '2px' },
	background: null,
	fonts: [],
	appWide: false
};

const children = createRawSnippet(() => ({
	render: () => '<div><div class="pin" data-testid="pin">pinned</div><p class="hud">hud</p></div>'
}));

describe('the home surface', () => {
	it('applies tokens, the scheme and the server CSS inside the surface only', async () => {
		const screen = await render(HomeSurface, {
			theme,
			// What the server sends: already scoped to the surface.
			css: '[data-home-surface] .hud { color: rgb(255, 43, 214); } [data-home-surface] .pin { position: fixed; top: 0; left: 0; width: 50px; height: 50px; }',
			children
		});
		const surface = screen.container.querySelector<HTMLElement>('[data-home-surface]')!;
		expect(surface.dataset.homeScheme).toBe('dark');
		expect(surface.style.getPropertyValue('--primary')).toBe('#ff2bd6');
		expect(getComputedStyle(surface).backgroundColor).toBe('rgb(18, 4, 40)');
		// `layout paint style` computes to `content`.
		expect(getComputedStyle(surface).contain).toMatch(/paint|content/);
		expect(getComputedStyle(surface.querySelector('.hud')!).color).toBe('rgb(255, 43, 214)');
		expect(surface.querySelector('style[data-home-css]')!.textContent).toContain('.hud');

		// position: fixed is relative to the surface, not the viewport.
		surface.style.marginTop = '120px';
		surface.style.marginLeft = '80px';
		const pin = surface.querySelector<HTMLElement>('.pin')!.getBoundingClientRect();
		const box = surface.getBoundingClientRect();
		expect(pin.top).toBeGreaterThanOrEqual(box.top);
		expect(pin.left).toBeGreaterThanOrEqual(box.left);

		// A theme change removes the old tokens.
		await screen.rerender({ theme: null, css: '', children });
		expect(surface.style.getPropertyValue('--primary')).toBe('');
		expect(surface.dataset.homeScheme).toBeUndefined();
		expect(surface.querySelector('style[data-home-css]')).toBeNull();
	});
});

describe('the home grid', () => {
	const layout = parseGridLayout({
		kind: 'grid',
		rowHeight: 50,
		gap: 10,
		blocks: [
			{ id: 'later', type: 'not-a-block', x: 0, y: 2, w: 12, h: 2, title: 'Later' },
			{ id: 'first', type: 'also-unknown', x: 6, y: 0, w: 6, h: 1, frame: 'bare' },
			{ id: 'left', type: 'nope', x: 0, y: 0, w: 6, h: 2, frame: 'none' }
		]
	});

	it('places blocks in their cells and shows unknown blocks as unavailable', async () => {
		const screen = await render(HomeGrid, { layout, phone: false });
		const blocks = [
			...screen.container.querySelectorAll<HTMLElement>('[data-testid="home-block"]')
		];
		expect(blocks.map((b) => b.dataset.blockId)).toEqual(['later', 'first', 'left']);
		expect(
			screen.container.querySelectorAll('[data-testid="home-block-unavailable"]')
		).toHaveLength(3);
		const later = blocks[0].parentElement!.getBoundingClientRect();
		const left = blocks[2].parentElement!.getBoundingClientRect();
		expect(later.height).toBe(110);
		expect(left.height).toBe(110);
		expect(later.top).toBeGreaterThanOrEqual(left.bottom);
		expect(blocks[0].dataset.frame).toBe('card');
		expect(blocks[0].textContent).toContain('Later');
	});

	it('stacks blocks by row and column on phones', async () => {
		const screen = await render(HomeGrid, { layout, phone: true });
		const ids = [
			...screen.container.querySelectorAll<HTMLElement>('[data-testid="home-block"]')
		].map((b) => b.dataset.blockId);
		expect(ids).toEqual(['left', 'first', 'later']);
	});
});
