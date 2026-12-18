import { describe, expect, it } from 'vitest';
import {
	defaultLayout,
	isKnownWidget,
	moveBefore,
	moveInOrder,
	moveWidget,
	newWidgetId,
	normalizeLayout,
	placeShortcut,
	railAgentIdsFor,
	railOrder,
	setShortcutShown,
	type Widget
} from './layout.svelte.ts';

const w = (id: string, type = 'markdown'): Widget => ({ id, type, size: 'md' });
const ids = (widgets: Widget[]) => widgets.map((x) => x.id);

describe('layout', () => {
	it('defaults to the v2 rail, room and board (spec 23 §4.5)', () => {
		const layout = normalizeLayout(undefined);
		expect(layout).toEqual(defaultLayout());
		expect(layout.version).toBe(2);
		expect(ids(layout.home.widgets)).toEqual(['jobs', 'artifacts', 'usage']);
		expect(layout.rail).toEqual({ agentIds: [], expanded: false, shortcuts: ['inbox', 'library'] });
		expect(layout.room).toEqual({ showResting: false, board: true });
	});

	it('keeps widgets and shortcuts of a newer server but shows only known ones', () => {
		const layout = normalizeLayout({
			version: 2,
			rail: { agentIds: ['a'], expanded: true, shortcuts: ['jobs', 'calendar'] },
			room: { showResting: true, board: false },
			home: {
				widgets: [
					{ id: 'a', type: 'markdown', size: 'md', options: { content: 'x' } },
					{ id: 'b', type: 'weather', size: 'sm' },
					{ id: 'c', type: 'inbox', size: 'huge' },
					{ type: 'inbox' },
					'junk'
				]
			}
		});
		expect(ids(layout.home.widgets)).toEqual(['a', 'b', 'c']);
		expect(layout.home.widgets[2].size).toBe('md');
		expect(layout.home.widgets.filter(isKnownWidget).map((x) => x.id)).toEqual(['a', 'c']);
		expect(layout.rail).toEqual({
			agentIds: ['a'],
			expanded: true,
			shortcuts: ['jobs', 'calendar']
		});
		expect(layout.room).toEqual({ showResting: true, board: false });
	});

	it('the retired agentGrid widget is not a known widget', () => {
		expect(isKnownWidget(w('g', 'agentGrid'))).toBe(false);
	});

	it('moves widgets among the visible ones and keeps unknown ones in place', () => {
		const widgets = [w('a'), w('x', 'weather'), w('b'), w('c')];
		expect(ids(moveWidget(widgets, 'c', -1))).toEqual(['a', 'x', 'c', 'b']);
		expect(ids(moveWidget(widgets, 'a', 1))).toEqual(['x', 'b', 'a', 'c']);
		expect(ids(moveWidget(widgets, 'a', -1))).toEqual(['a', 'x', 'b', 'c']);
		expect(ids(moveWidget(widgets, 'c', 1))).toEqual(['a', 'x', 'b', 'c']);
		expect(ids(moveBefore(widgets, 'c', 'a'))).toEqual(['c', 'a', 'x', 'b']);
		expect(ids(moveBefore(widgets, 'a', null))).toEqual(['x', 'b', 'c', 'a']);
	});

	it('finds a free widget id', () => {
		expect(newWidgetId([w('w2'), w('w3')])).toBe('w4');
		expect(newWidgetId([])).toBe('w1');
	});

	it('reorders, hides and shows shortcuts', () => {
		const items = ['inbox', 'jobs', 'future', 'logs'];
		expect(setShortcutShown(items, 'jobs', false)).toEqual(['inbox', 'future', 'logs']);
		expect(setShortcutShown(items, 'library', true)).toEqual([
			'inbox',
			'library',
			'jobs',
			'future',
			'logs'
		]);
		expect(setShortcutShown(['inbox'], 'usage', true)).toEqual(['inbox', 'usage']);
		expect(placeShortcut(items, 'logs', 'jobs')).toEqual(['inbox', 'logs', 'jobs', 'future']);
		expect(placeShortcut(items, 'inbox', null)).toEqual(['jobs', 'future', 'logs', 'inbox']);
	});

	it('orders the rail: the stored order first, then the other agents as listed (spec 23 §7.1)', () => {
		const agents = ['a', 'b', 'c', 'd'].map((id) => ({ id }));
		expect(railOrder(agents, ['c', 'gone', 'a']).map((a) => a.id)).toEqual(['c', 'a', 'b', 'd']);
		expect(railOrder(agents, []).map((a) => a.id)).toEqual(['a', 'b', 'c', 'd']);
	});

	it('saves a new rail order and keeps the place of agents it does not show', () => {
		expect(railAgentIdsFor(['b', 'a'], ['a', 'archived', 'b'])).toEqual(['b', 'a', 'archived']);
		const many = Array.from({ length: 205 }, (_, i) => `id${i}`);
		expect(railAgentIdsFor(many, [])).toHaveLength(200);
	});

	it('moves an agent with Alt+↑/↓', () => {
		const order = ['a', 'b', 'c'];
		expect(moveInOrder(order, 'c', -1)).toEqual(['a', 'c', 'b']);
		expect(moveInOrder(order, 'a', 1)).toEqual(['b', 'a', 'c']);
		expect(moveInOrder(order, 'a', -1)).toEqual(order);
		expect(moveInOrder(order, 'c', 1)).toEqual(order);
		expect(moveInOrder(order, 'x', 1)).toEqual(order);
	});
});
