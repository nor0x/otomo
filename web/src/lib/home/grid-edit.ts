import type { GridBlock, GridLayout } from './design.ts';

/** A block the grid editor's picker offers (spec 26 §6.4). */
export interface PickableBlock {
	/** The block type a grid block gets: a built-in name or `script:<name>`. */
	type: string;
	title: string;
	description: string;
	/** Home data scopes it reads, shown so the user knows what it shows. */
	data: string[];
}

// The grid editor's operations (spec 26 §6.4): move and resize snapped to cells, add, remove and change blocks, with
// blocks that would overlap pushed down. All functions return a new layout; the editor keeps them in a History.

/** Rows a block takes while editing; an `auto` block counts as one row. */
export const rowsOf = (block: Pick<GridBlock, 'h'>): number => (block.h === 'auto' ? 1 : block.h);

const overlaps = (a: GridBlock, b: GridBlock) =>
	a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + rowsOf(b) && b.y < a.y + rowsOf(a);

/**
 * Pushes blocks that overlap `fixed` (and then each other) down below it, top to bottom, so the block the user moved
 * keeps its place.
 */
export function settle(blocks: readonly GridBlock[], fixed: string): GridBlock[] {
	const moved = blocks.find((b) => b.id === fixed);
	if (!moved) return [...blocks];
	const placed: GridBlock[] = [moved];
	const rest = blocks
		.filter((b) => b.id !== fixed)
		.sort((a, b) => a.y - b.y || a.x - b.x)
		.map((b) => ({ ...b }));
	for (const block of rest) {
		let blocker = placed.find((p) => overlaps(p, block));
		while (blocker) {
			block.y = blocker.y + rowsOf(blocker);
			blocker = placed.find((p) => overlaps(p, block));
		}
		placed.push(block);
	}
	// The original order, so that keyed rendering and the saved file stay stable.
	const byId = new Map(placed.map((b) => [b.id, b]));
	return blocks.map((b) => byId.get(b.id)!);
}

const clamp = (value: number, min: number, max: number) =>
	Math.min(max, Math.max(min, Math.round(value)));

function change(
	layout: GridLayout,
	id: string,
	patch: (block: GridBlock) => GridBlock
): GridLayout {
	const blocks = layout.blocks.map((b) => (b.id === id ? patch(b) : b));
	return { ...layout, blocks: settle(blocks, id) };
}

/** Moves a block to a cell, kept inside the 12 columns. */
export function moveBlock(layout: GridLayout, id: string, x: number, y: number): GridLayout {
	return change(layout, id, (b) => ({
		...b,
		x: clamp(x, 0, layout.columns - b.w),
		y: clamp(y, 0, 999)
	}));
}

/** Resizes a block to `w` columns and `h` rows (a resized `auto` block gets a fixed height). */
export function resizeBlock(layout: GridLayout, id: string, w: number, h: number): GridLayout {
	return change(layout, id, (b) => ({
		...b,
		w: clamp(w, 1, layout.columns - b.x),
		h: clamp(h, 1, 24)
	}));
}

/** Changes a block's settings (title, frame, class, options, height mode); placement stays. */
export function updateBlock(
	layout: GridLayout,
	id: string,
	patch: Partial<Omit<GridBlock, 'id' | 'x' | 'y'>>
): GridLayout {
	return change(layout, id, (b) => ({ ...b, ...patch }));
}

export function removeBlock(layout: GridLayout, id: string): GridLayout {
	return { ...layout, blocks: layout.blocks.filter((b) => b.id !== id) };
}

/** A block id not used in the layout, from the block's type. */
export function freshId(layout: GridLayout, type: string): string {
	const base =
		type
			.replace(/^script:/, '')
			.replace(/[^A-Za-z0-9_-]/g, '-')
			.slice(0, 30) || 'block';
	const used = new Set(layout.blocks.map((b) => b.id));
	if (!used.has(base)) return base;
	for (let n = 2; ; n++) if (!used.has(`${base}-${n}`)) return `${base}-${n}`;
}

/** Adds a block of `type` below the others, full width for wide blocks or half width otherwise. */
export function addBlock(
	layout: GridLayout,
	type: string,
	options: Record<string, unknown> = {},
	size: { w: number; h: number } = { w: 6, h: 3 }
): { layout: GridLayout; id: string } {
	const id = freshId(layout, type);
	const bottom = Math.max(0, ...layout.blocks.map((b) => b.y + rowsOf(b)));
	const block: GridBlock = {
		id,
		type,
		x: 0,
		y: bottom,
		w: clamp(size.w, 1, layout.columns),
		h: clamp(size.h, 1, 24),
		frame: 'card',
		options
	};
	return { layout: { ...layout, blocks: [...layout.blocks, block] }, id };
}

/** The cell under a point of the grid element (for dragging), given its size. */
export function cellAt(
	layout: Pick<GridLayout, 'columns' | 'rowHeight' | 'gap'>,
	width: number,
	point: { x: number; y: number }
): { x: number; y: number } {
	const column = (width + layout.gap) / layout.columns;
	return {
		x: clamp(Math.floor(point.x / column), 0, layout.columns - 1),
		y: clamp(Math.floor(point.y / (layout.rowHeight + layout.gap)), 0, 999)
	};
}

/** How many columns and rows a drag of `dx`, `dy` pixels spans, rounded to the nearest cell. */
export function cellsOf(
	layout: Pick<GridLayout, 'columns' | 'rowHeight' | 'gap'>,
	width: number,
	delta: { x: number; y: number }
): { x: number; y: number } {
	const column = (width + layout.gap) / layout.columns;
	return {
		x: Math.round(delta.x / column),
		y: Math.round(delta.y / (layout.rowHeight + layout.gap))
	};
}

/** The layout as the design file stores it (§4.4): defaults are written out, empty fields left out. */
export function serializeGridLayout(layout: GridLayout): Record<string, unknown> {
	return {
		kind: 'grid',
		columns: layout.columns,
		rowHeight: layout.rowHeight,
		gap: layout.gap,
		phone: layout.phone,
		blocks: layout.blocks.map((b) => {
			const out: Record<string, unknown> = {
				id: b.id,
				type: b.type,
				x: b.x,
				y: b.y,
				w: b.w,
				h: b.h
			};
			if (b.title) out.title = b.title;
			out.frame = b.frame;
			if (b.class) out.class = b.class;
			if (Object.keys(b.options).length) out.options = b.options;
			return out;
		})
	};
}

/** Undo and redo over editor states, at most `limit` steps back. */
export class History<T> {
	#past: T[] = [];
	#future: T[] = [];

	constructor(
		public current: T,
		private readonly limit = 100
	) {}

	get canUndo(): boolean {
		return this.#past.length > 0;
	}

	get canRedo(): boolean {
		return this.#future.length > 0;
	}

	push(next: T): T {
		this.#past.push(this.current);
		if (this.#past.length > this.limit) this.#past.shift();
		this.#future = [];
		this.current = next;
		return next;
	}

	undo(): T {
		const previous = this.#past.pop();
		if (previous !== undefined) {
			this.#future.push(this.current);
			this.current = previous;
		}
		return this.current;
	}

	redo(): T {
		const next = this.#future.pop();
		if (next !== undefined) {
			this.#past.push(this.current);
			this.current = next;
		}
		return this.current;
	}
}
