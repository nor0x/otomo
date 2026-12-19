// Choosing and laying out home designs (spec 26 §4.4, §4.6, §6.1). Pure functions; the components render the result.

/** The design shown when nothing else is chosen, in safe mode, and when a design cannot be shown. */
export const defaultDesign = 'otomo/otomo#room';

/** `<author>/<pack>#<name>`. */
export const designRefPattern =
	/^[a-z0-9][a-z0-9-]{0,39}\/[a-z0-9][a-z0-9-]{0,39}#[a-z0-9][a-z0-9-]{0,39}$/;

export function isDesignRef(value: unknown): value is string {
	return typeof value === 'string' && value.length <= 125 && designRefPattern.test(value);
}

/** The `home` preference (§4.6). */
export interface HomePreference {
	designId: string | null;
	phoneDesignId: string | null;
	kiosk: { hideRail: boolean };
}

export function normalizeHomePreference(value: unknown): HomePreference {
	const v = (value && typeof value === 'object' ? value : {}) as Record<string, unknown>;
	const kiosk = (v.kiosk && typeof v.kiosk === 'object' ? v.kiosk : {}) as Record<string, unknown>;
	return {
		designId: isDesignRef(v.designId) ? v.designId : null,
		phoneDesignId: isDesignRef(v.phoneDesignId) ? v.phoneDesignId : null,
		kiosk: { hideRail: kiosk.hideRail === true }
	};
}

/** Why the page shows the design it shows. */
export type DesignSource = 'chosen' | 'safe' | 'preview';

export interface DesignChoice {
	ref: string;
	version: number | null;
	source: DesignSource;
}

/**
 * Which design to show: `?safe` (or the tab's safe mode) wins, then `?preview=<ref>[&version=n]`, then the phone
 * design below 640 px, then the chosen design; anything missing or malformed is Room.
 */
export function chooseDesign(options: {
	preference: HomePreference;
	phone: boolean;
	safe: boolean;
	search: Pick<URLSearchParams, 'get' | 'has'>;
}): DesignChoice {
	if (options.safe || options.search.has('safe')) {
		return { ref: defaultDesign, version: null, source: 'safe' };
	}
	const preview = options.search.get('preview');
	if (isDesignRef(preview)) {
		const version = Number(options.search.get('version'));
		return {
			ref: preview,
			version: Number.isInteger(version) && version > 0 ? version : null,
			source: 'preview'
		};
	}
	const chosen =
		(options.phone ? options.preference.phoneDesignId : null) ?? options.preference.designId;
	return { ref: chosen ?? defaultDesign, version: null, source: 'chosen' };
}

// ── Grid ────────────────────────────────────────────────────────────────────────────────────────

export type BlockFrame = 'card' | 'bare' | 'none';

export interface GridBlock {
	id: string;
	type: string;
	x: number;
	y: number;
	w: number;
	/** Rows, or `auto`: the block's natural height (at least one row). */
	h: number | 'auto';
	title?: string;
	frame: BlockFrame;
	class?: string;
	options: Record<string, unknown>;
}

export interface GridLayout {
	kind: 'grid';
	columns: number;
	rowHeight: number;
	gap: number;
	phone: 'stack' | 'fallback';
	blocks: GridBlock[];
}

/** Thrown for a layout the renderer cannot show; the page falls back to Room with its message. */
export class DesignError extends Error {}

const clamp = (value: unknown, min: number, max: number, fallback: number): number =>
	typeof value === 'number' && Number.isFinite(value)
		? Math.min(max, Math.max(min, Math.round(value)))
		: fallback;

const frames: readonly BlockFrame[] = ['card', 'bare', 'none'];

/** Reads a grid layout as the server validated it, with the defaults of §4.4. */
export function parseGridLayout(layout: unknown): GridLayout {
	const v = (layout && typeof layout === 'object' ? layout : {}) as Record<string, unknown>;
	if (v.kind !== 'grid') throw new DesignError(`Layout kind '${String(v.kind)}' is not a grid.`);
	if (!Array.isArray(v.blocks)) throw new DesignError('The grid has no blocks.');
	const blocks = v.blocks.map((value, index): GridBlock => {
		const b = (value && typeof value === 'object' ? value : {}) as Record<string, unknown>;
		if (typeof b.type !== 'string' || !b.type)
			throw new DesignError(`Block ${index + 1} has no type.`);
		const x = clamp(b.x, 0, 11, 0);
		return {
			id: typeof b.id === 'string' && b.id ? b.id : `block-${index + 1}`,
			type: b.type,
			x,
			y: clamp(b.y, 0, 999, 0),
			w: clamp(b.w, 1, 12 - x, 12 - x),
			h: b.h === 'auto' ? 'auto' : clamp(b.h, 1, 24, 1),
			title: typeof b.title === 'string' ? b.title : undefined,
			frame: frames.includes(b.frame as BlockFrame) ? (b.frame as BlockFrame) : 'card',
			class:
				typeof b.class === 'string' && /^[a-z0-9_ -]{0,80}$/.test(b.class) ? b.class : undefined,
			options:
				b.options && typeof b.options === 'object' && !Array.isArray(b.options)
					? (b.options as Record<string, unknown>)
					: {}
		};
	});
	return {
		kind: 'grid',
		columns: 12,
		rowHeight: clamp(v.rowHeight, 24, 240, 72),
		gap: clamp(v.gap, 0, 48, 12),
		phone: v.phone === 'fallback' ? 'fallback' : 'stack',
		blocks
	};
}

/** Blocks in the phone stack's order: by row, then column. */
export function stackOrder(blocks: readonly GridBlock[]): GridBlock[] {
	return [...blocks].sort((a, b) => a.y - b.y || a.x - b.x);
}

/** The CSS grid placement of a block; a fixed height is exact, `auto` grows its row. */
export function gridPlacement(
	block: GridBlock,
	layout: Pick<GridLayout, 'rowHeight' | 'gap'>
): string {
	const rows = block.h === 'auto' ? 1 : block.h;
	const parts = [
		`grid-column: ${block.x + 1} / span ${block.w}`,
		`grid-row: ${block.y + 1} / span ${rows}`
	];
	if (block.h !== 'auto') {
		parts.push(`height: ${rows * layout.rowHeight + (rows - 1) * layout.gap}px`);
	}
	return parts.join('; ');
}

/** The phone stack's minimum height of a block: half its grid height (§6.1). */
export function stackMinHeight(block: GridBlock, layout: Pick<GridLayout, 'rowHeight'>): number {
	return block.h === 'auto' ? 0 : Math.round((block.h * layout.rowHeight) / 2);
}

/**
 * Room's layout (the built-in `otomo/otomo#room`), kept in the client so that safe mode and the fallback never depend
 * on the server or a pack: the room followed by the board.
 */
export const roomLayout: GridLayout = {
	kind: 'grid',
	columns: 12,
	rowHeight: 72,
	gap: 32,
	phone: 'stack',
	blocks: [
		{ id: 'room', type: 'room', x: 0, y: 0, w: 12, h: 'auto', frame: 'none', options: {} },
		{ id: 'board', type: 'board', x: 0, y: 1, w: 12, h: 'auto', frame: 'none', options: {} }
	]
};
