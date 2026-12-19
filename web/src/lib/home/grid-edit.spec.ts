import { describe, expect, it } from 'vitest';
import type { GridBlock, GridLayout } from './design.ts';
import {
	addBlock,
	cellAt,
	cellsOf,
	freshId,
	History,
	moveBlock,
	removeBlock,
	resizeBlock,
	serializeGridLayout,
	settle,
	updateBlock
} from './grid-edit.ts';

const block = (id: string, x: number, y: number, w: number, h: GridBlock['h']): GridBlock => ({
	id,
	type: 'clock',
	x,
	y,
	w,
	h,
	frame: 'card',
	options: {}
});

const grid = (...blocks: GridBlock[]): GridLayout => ({
	kind: 'grid',
	columns: 12,
	rowHeight: 72,
	gap: 12,
	phone: 'stack',
	blocks
});

const at = (layout: GridLayout, id: string) => layout.blocks.find((b) => b.id === id)!;

describe('grid editing', () => {
	it('moves a block inside the columns and pushes overlapped blocks down', () => {
		const layout = grid(block('a', 0, 0, 6, 2), block('b', 6, 0, 6, 2), block('c', 6, 2, 6, 1));
		const moved = moveBlock(layout, 'a', 9, 0);
		expect(at(moved, 'a')).toMatchObject({ x: 6, y: 0 });
		expect(at(moved, 'b').y).toBe(2);
		expect(at(moved, 'c').y).toBe(4);
		expect(moved.blocks.map((b) => b.id)).toEqual(['a', 'b', 'c']);
		expect(layout.blocks[0].x).toBe(0);
	});

	it('resizes within the grid and gives an auto block a fixed height', () => {
		const layout = grid(block('a', 4, 0, 4, 'auto'), block('b', 0, 1, 12, 2));
		const resized = resizeBlock(layout, 'a', 20, 3);
		expect(at(resized, 'a')).toMatchObject({ w: 8, h: 3 });
		expect(at(resized, 'b').y).toBe(3);
		expect(at(resizeBlock(layout, 'a', 0, 99), 'a')).toMatchObject({ w: 1, h: 24 });
	});

	it('adds blocks below the others with fresh ids, changes and removes them', () => {
		const layout = grid(block('clock', 0, 0, 6, 2));
		const { layout: added, id } = addBlock(layout, 'clock', { format: '24h' });
		expect(id).toBe('clock-2');
		expect(at(added, id)).toMatchObject({ x: 0, y: 2, w: 6, h: 3, options: { format: '24h' } });
		expect(freshId(added, 'script:me/pack#chart')).toBe('me-pack-chart');
		const titled = updateBlock(added, id, { title: 'Time', frame: 'bare' });
		expect(at(titled, id)).toMatchObject({ title: 'Time', frame: 'bare', x: 0, y: 2 });
		expect(removeBlock(titled, id).blocks.map((b) => b.id)).toEqual(['clock']);
	});

	it('keeps blocks that do not overlap where they are', () => {
		const blocks = [block('a', 0, 0, 6, 2), block('b', 6, 0, 6, 2)];
		expect(settle(blocks, 'a')).toEqual(blocks);
	});

	it('maps pointer positions and drags to cells', () => {
		const layout = grid();
		// 12 columns of 89 px with 12 px gaps make 1200 px.
		expect(cellAt(layout, 1200, { x: 0, y: 0 })).toEqual({ x: 0, y: 0 });
		expect(cellAt(layout, 1200, { x: 1199, y: 170 })).toEqual({ x: 11, y: 2 });
		expect(cellsOf(layout, 1200, { x: 160, y: -90 })).toEqual({ x: 2, y: -1 });
	});

	it('serializes the layout as the design file stores it', () => {
		const layout = grid({ ...block('a', 0, 0, 6, 'auto'), title: 'A', options: { n: 1 } });
		expect(serializeGridLayout(layout)).toEqual({
			kind: 'grid',
			columns: 12,
			rowHeight: 72,
			gap: 12,
			phone: 'stack',
			blocks: [
				{
					id: 'a',
					type: 'clock',
					x: 0,
					y: 0,
					w: 6,
					h: 'auto',
					title: 'A',
					frame: 'card',
					options: { n: 1 }
				}
			]
		});
	});

	it('undoes and redoes, and a new step clears the redo', () => {
		const history = new History(1);
		history.push(2);
		history.push(3);
		expect(history.undo()).toBe(2);
		expect(history.undo()).toBe(1);
		expect(history.canUndo).toBe(false);
		expect(history.redo()).toBe(2);
		history.push(5);
		expect(history.canRedo).toBe(false);
		expect(history.current).toBe(5);
	});
});
