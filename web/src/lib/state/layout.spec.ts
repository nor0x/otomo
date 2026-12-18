import { describe, expect, it } from 'vitest';
import {
	defaultLayout,
	isKnownWidget,
	moveBefore,
	moveNavItem,
	moveWidget,
	newWidgetId,
	normalizeLayout,
	placeNavItem,
	setNavItemShown,
	type Widget
} from './layout.svelte.ts';

const w = (id: string, type = 'markdown'): Widget => ({ id, type, size: 'md' });
const ids = (widgets: Widget[]) => widgets.map((x) => x.id);

describe('layout', () => {
	it('defaults to the overview of spec 17 and every nav item', () => {
		const layout = normalizeLayout(undefined);
		expect(layout).toEqual(defaultLayout());
		expect(ids(layout.home.widgets)).toEqual(['agents', 'inbox', 'running', 'jobs']);
		expect(layout.sidebar.items).toContain('logs');
	});

	it('keeps widgets and nav items of a newer server but shows only known ones', () => {
		const layout = normalizeLayout({
			version: 1,
			sidebar: { items: ['agents', 'calendar'], pinnedAgentIds: ['a'], collapsed: true },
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
		expect(layout.sidebar).toEqual({
			items: ['agents', 'calendar'],
			pinnedAgentIds: ['a'],
			collapsed: true
		});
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

	it('reorders, hides and shows sidebar items', () => {
		const items = ['overview', 'agents', 'future', 'jobs'];
		expect(moveNavItem(items, 'jobs', -1)).toEqual(['overview', 'jobs', 'future', 'agents']);
		expect(moveNavItem(items, 'overview', -1)).toEqual(items);
		expect(setNavItemShown(items, 'agents', false)).toEqual(['overview', 'future', 'jobs']);
		expect(setNavItemShown(items, 'inbox', true)).toEqual([
			'overview',
			'inbox',
			'agents',
			'future',
			'jobs'
		]);
		expect(setNavItemShown(items, 'logs', true)).toEqual([...items, 'logs']);
		expect(placeNavItem(items, 'jobs', 'agents')).toEqual(['overview', 'jobs', 'agents', 'future']);
		expect(placeNavItem(items, 'overview', null)).toEqual(['agents', 'future', 'jobs', 'overview']);
	});
});
