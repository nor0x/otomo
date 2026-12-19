import { describe, expect, it } from 'vitest';
import {
	chooseDesign,
	defaultDesign,
	DesignError,
	gridPlacement,
	normalizeHomePreference,
	parseGridLayout,
	stackMinHeight,
	stackOrder
} from './design.ts';

const preference = (designId: string | null, phoneDesignId: string | null = null) =>
	normalizeHomePreference({ designId, phoneDesignId });

describe('choosing the home design', () => {
	it('shows the chosen design, the phone design on phones, and Room otherwise', () => {
		const search = new URLSearchParams();
		expect(
			chooseDesign({ preference: preference(null), phone: false, safe: false, search })
		).toEqual({
			ref: defaultDesign,
			version: null,
			source: 'chosen'
		});
		const both = preference('nor0x/synthwave#wall', 'local/local#pocket');
		expect(chooseDesign({ preference: both, phone: false, safe: false, search }).ref).toBe(
			'nor0x/synthwave#wall'
		);
		expect(chooseDesign({ preference: both, phone: true, safe: false, search }).ref).toBe(
			'local/local#pocket'
		);
		expect(
			chooseDesign({ preference: preference('a/b#c'), phone: true, safe: false, search }).ref
		).toBe('a/b#c');
	});

	it('puts safe mode before previews and previews before the chosen design', () => {
		const chosen = preference('a/b#c');
		const preview = new URLSearchParams('preview=x/y%23z&version=3');
		expect(
			chooseDesign({ preference: chosen, phone: false, safe: false, search: preview })
		).toEqual({
			ref: 'x/y#z',
			version: 3,
			source: 'preview'
		});
		expect(
			chooseDesign({ preference: chosen, phone: false, safe: true, search: preview }).source
		).toBe('safe');
		expect(
			chooseDesign({
				preference: chosen,
				phone: false,
				safe: false,
				search: new URLSearchParams('safe')
			})
		).toEqual({ ref: defaultDesign, version: null, source: 'safe' });
		// A malformed preview is ignored, a malformed version too.
		expect(
			chooseDesign({
				preference: chosen,
				phone: false,
				safe: false,
				search: new URLSearchParams('preview=<script>')
			}).ref
		).toBe('a/b#c');
		expect(
			chooseDesign({
				preference: chosen,
				phone: false,
				safe: false,
				search: new URLSearchParams('preview=x/y%23z&version=-1')
			}).version
		).toBeNull();
	});

	it('normalizes the preference', () => {
		expect(normalizeHomePreference({ designId: 'not a ref', kiosk: { hideRail: true } })).toEqual({
			designId: null,
			phoneDesignId: null,
			kiosk: { hideRail: true }
		});
		expect(normalizeHomePreference(undefined).kiosk.hideRail).toBe(false);
	});
});

describe('grid layouts', () => {
	it('fill in the defaults and clamp what is out of range', () => {
		const layout = parseGridLayout({
			kind: 'grid',
			blocks: [
				{ id: 'a', type: 'room', x: 10, y: 0, w: 8, h: 99, frame: 'weird', class: 'BAD<' },
				{
					type: 'clock',
					x: 0,
					y: 2,
					w: 2,
					h: 'auto',
					frame: 'bare',
					title: 'Time',
					options: { format: 'HH:mm' }
				}
			]
		});
		expect(layout).toMatchObject({ columns: 12, rowHeight: 72, gap: 12, phone: 'stack' });
		expect(layout.blocks[0]).toMatchObject({ x: 10, w: 2, h: 24, frame: 'card', class: undefined });
		expect(layout.blocks[1]).toMatchObject({
			id: 'block-2',
			h: 'auto',
			frame: 'bare',
			title: 'Time',
			options: { format: 'HH:mm' }
		});
		expect(
			parseGridLayout({ kind: 'grid', rowHeight: 1000, gap: -4, phone: 'fallback', blocks: [] })
		).toMatchObject({
			rowHeight: 240,
			gap: 0,
			phone: 'fallback'
		});
	});

	it('refuse what is not a grid', () => {
		expect(() => parseGridLayout({ kind: 'template' })).toThrow(DesignError);
		expect(() => parseGridLayout({ kind: 'grid' })).toThrow(DesignError);
		expect(() => parseGridLayout({ kind: 'grid', blocks: [{ x: 0 }] })).toThrow(/no type/);
	});

	it('place blocks in cells, with exact heights for fixed blocks', () => {
		const [fixed, auto] = parseGridLayout({
			kind: 'grid',
			blocks: [
				{ id: 'f', type: 'clock', x: 2, y: 1, w: 4, h: 3 },
				{ id: 'a', type: 'room', x: 0, y: 0, w: 12, h: 'auto' }
			]
		}).blocks;
		expect(gridPlacement(fixed, { rowHeight: 72, gap: 12 })).toBe(
			'grid-column: 3 / span 4; grid-row: 2 / span 3; height: 240px'
		);
		expect(gridPlacement(auto, { rowHeight: 72, gap: 12 })).toBe(
			'grid-column: 1 / span 12; grid-row: 1 / span 1'
		);
		expect(stackMinHeight(fixed, { rowHeight: 72 })).toBe(108);
		expect(stackMinHeight(auto, { rowHeight: 72 })).toBe(0);
		expect(stackOrder([fixed, auto]).map((b) => b.id)).toEqual(['a', 'f']);
	});
});
