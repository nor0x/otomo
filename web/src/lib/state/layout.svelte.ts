import type { RealtimeHub } from '#lib/realtime/hub.svelte.ts';
import { PreferenceDoc, type PreferenceApi } from './preference-doc.svelte.ts';

// The `layout` preference (spec 20 §4.1): which sidebar items show and in which order, which agents are pinned, and the
// overview dashboard's widgets. The server validates it against layout.schema.json; this module keeps what it does not
// know (widget types or nav items of a newer server) so a save never drops them, and only shows what it knows (§6.2).

export const navItemIds = [
	'overview',
	'inbox',
	'agents',
	'artifacts',
	'jobs',
	'knowledge',
	'skills',
	'usage',
	'logs'
] as const;
export type NavItemId = (typeof navItemIds)[number];

export const widgetTypes = [
	'agentGrid',
	'inbox',
	'runningNow',
	'upcomingJobs',
	'usage',
	'pinnedArtifacts',
	'artifact',
	'markdown',
	'quickPrompt',
	'jobStatus'
] as const;
export type WidgetType = (typeof widgetTypes)[number];

export const widgetSizes = ['sm', 'md', 'lg', 'full'] as const;
export type WidgetSize = (typeof widgetSizes)[number];

/** The limits of layout.schema.json, so forms stop before the server says no. */
export const layoutLimits = {
	widgets: 40,
	pinnedAgents: 50,
	title: 100,
	markdown: 20_000,
	placeholder: 200,
	pinnedArtifacts: { min: 1, max: 24 },
	jobRuns: { min: 1, max: 20 }
} as const;

export type UsageRange = '24h' | '7d' | '30d';

export interface WidgetOptions {
	range?: UsageRange;
	limit?: number;
	artifactId?: string;
	content?: string;
	agentId?: string;
	placeholder?: string;
	jobId?: string;
	count?: number;
}

export interface Widget {
	id: string;
	/** A type this client may not know (a newer server's); see `isKnownWidget`. */
	type: string;
	size: WidgetSize;
	title?: string;
	options?: WidgetOptions;
}

export interface Layout {
	version: 1;
	sidebar: { items: string[]; pinnedAgentIds: string[]; collapsed: boolean };
	home: { widgets: Widget[] };
}

/** What each widget type needs: its default size and the options it cannot do without. */
export const widgetCatalog: Record<
	WidgetType,
	{ size: WidgetSize; required: (keyof WidgetOptions)[]; configurable: boolean }
> = {
	agentGrid: { size: 'lg', required: [], configurable: false },
	inbox: { size: 'sm', required: [], configurable: false },
	runningNow: { size: 'md', required: [], configurable: false },
	upcomingJobs: { size: 'md', required: [], configurable: false },
	usage: { size: 'sm', required: [], configurable: true },
	pinnedArtifacts: { size: 'lg', required: [], configurable: true },
	artifact: { size: 'lg', required: ['artifactId'], configurable: true },
	markdown: { size: 'md', required: ['content'], configurable: true },
	quickPrompt: { size: 'md', required: ['agentId'], configurable: true },
	jobStatus: { size: 'md', required: ['jobId'], configurable: true }
};

export function isKnownWidget(widget: Widget): widget is Widget & { type: WidgetType } {
	return (widgetTypes as readonly string[]).includes(widget.type);
}

export function isKnownNavItem(item: string): item is NavItemId {
	return (navItemIds as readonly string[]).includes(item);
}

/** The server's default (PreferenceSchemas.Default): every nav item, and the overview of spec 17 as widgets. */
export function defaultLayout(): Layout {
	return {
		version: 1,
		sidebar: { items: [...navItemIds], pinnedAgentIds: [], collapsed: false },
		home: {
			widgets: [
				{ id: 'agents', type: 'agentGrid', size: 'lg' },
				{ id: 'inbox', type: 'inbox', size: 'sm' },
				{ id: 'running', type: 'runningNow', size: 'md' },
				{ id: 'jobs', type: 'upcomingJobs', size: 'md' }
			]
		}
	};
}

function isRecord(value: unknown): value is Record<string, unknown> {
	return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function strings(value: unknown): string[] | null {
	return Array.isArray(value) ? value.filter((v): v is string => typeof v === 'string') : null;
}

/**
 * Reads a stored layout leniently. Widgets and nav items of unknown types are kept (they belong to a newer server and
 * the server checks them), but entries that are not even shaped like one are dropped.
 */
export function normalizeLayout(value: unknown): Layout {
	const d = defaultLayout();
	if (!isRecord(value)) return d;
	const sidebar = isRecord(value.sidebar) ? value.sidebar : {};
	const home = isRecord(value.home) ? value.home : {};
	const widgets = Array.isArray(home.widgets)
		? home.widgets.filter(isRecord).flatMap((w): Widget[] => {
				if (typeof w.id !== 'string' || typeof w.type !== 'string') return [];
				const size = (widgetSizes as readonly unknown[]).includes(w.size)
					? (w.size as WidgetSize)
					: 'md';
				const widget: Widget = { id: w.id, type: w.type, size };
				if (typeof w.title === 'string') widget.title = w.title;
				if (isRecord(w.options)) widget.options = { ...w.options };
				return [widget];
			})
		: d.home.widgets;
	return {
		version: 1,
		sidebar: {
			items: strings(sidebar.items) ?? d.sidebar.items,
			pinnedAgentIds: strings(sidebar.pinnedAgentIds) ?? [],
			collapsed: sidebar.collapsed === true
		},
		home: { widgets }
	};
}

/** A widget id not used in `widgets` (`^[A-Za-z0-9_-]{1,40}$`). */
export function newWidgetId(widgets: readonly Widget[]): string {
	const used = widgets.map((w) => w.id);
	for (let n = widgets.length + 1; ; n++) {
		const id = `w${n}`;
		if (!used.includes(id)) return id;
	}
}

/**
 * Moves the widget `id` past `delta` widgets this client shows (unknown ones keep their place among the others).
 * Returns a new array; the same one when the widget cannot move.
 */
export function moveWidget(widgets: readonly Widget[], id: string, delta: number): Widget[] {
	const visible = widgets.filter(isKnownWidget);
	const from = visible.findIndex((w) => w.id === id);
	const to = from + delta;
	if (from < 0 || to < 0 || to >= visible.length || delta === 0) return [...widgets];
	return moveBefore(widgets, id, delta > 0 ? (visible[to + 1]?.id ?? null) : visible[to].id);
}

/** Moves the widget `id` in front of `beforeId` (to the end when null), for drag and drop. */
export function moveBefore(
	widgets: readonly Widget[],
	id: string,
	beforeId: string | null
): Widget[] {
	const moving = widgets.find((w) => w.id === id);
	if (!moving || beforeId === id) return [...widgets];
	const rest = widgets.filter((w) => w.id !== id);
	const at = beforeId === null ? rest.length : rest.findIndex((w) => w.id === beforeId);
	rest.splice(at < 0 ? rest.length : at, 0, moving);
	return rest;
}

/** Moves a sidebar item up or down among the items this client knows. */
export function moveNavItem(items: readonly string[], id: string, delta: number): string[] {
	const visible = items.filter(isKnownNavItem);
	const from = visible.indexOf(id as NavItemId);
	const to = from + delta;
	if (from < 0 || to < 0 || to >= visible.length) return [...items];
	const swap = visible[to];
	return items.map((item) => (item === id ? swap : item === swap ? id : item));
}

/** Moves a sidebar item in front of `beforeId` (to the end when null), for drag and drop. */
export function placeNavItem(
	items: readonly string[],
	id: string,
	beforeId: string | null
): string[] {
	if (!items.includes(id) || beforeId === id) return [...items];
	const rest = items.filter((item) => item !== id);
	const at = beforeId === null ? rest.length : rest.indexOf(beforeId);
	rest.splice(at < 0 ? rest.length : at, 0, id);
	return rest;
}

/** Shows or hides a sidebar item; a shown item goes back where the default order puts it. */
export function setNavItemShown(items: readonly string[], id: NavItemId, shown: boolean): string[] {
	if (!shown) return items.filter((item) => item !== id);
	if (items.includes(id)) return [...items];
	const order = navItemIds.indexOf(id);
	const next = [...items];
	const at = next.findIndex((item) => isKnownNavItem(item) && navItemIds.indexOf(item) > order);
	next.splice(at < 0 ? next.length : at, 0, id);
	return next;
}

class LayoutState {
	readonly doc: PreferenceDoc<Layout>;

	constructor(api?: PreferenceApi) {
		this.doc = new PreferenceDoc('layout', normalizeLayout, api);
	}

	get value(): Layout {
		return this.doc.value;
	}

	/** The sidebar items this client knows, in the user's order. */
	get navItems(): NavItemId[] {
		return this.value.sidebar.items.filter(isKnownNavItem);
	}

	get pinnedAgentIds(): string[] {
		return this.value.sidebar.pinnedAgentIds;
	}

	get collapsed(): boolean {
		return this.value.sidebar.collapsed;
	}

	isPinned(agentId: string): boolean {
		return this.pinnedAgentIds.includes(agentId);
	}

	change(mutate: (layout: Layout) => Layout): Promise<void> {
		return this.doc.change(mutate);
	}

	changeSidebar(mutate: (sidebar: Layout['sidebar']) => Layout['sidebar']): Promise<void> {
		return this.doc.change((layout) => ({ ...layout, sidebar: mutate({ ...layout.sidebar }) }));
	}

	setPinned(agentId: string, pinned: boolean): Promise<void> {
		return this.changeSidebar((sidebar) => ({
			...sidebar,
			pinnedAgentIds: pinned
				? [...sidebar.pinnedAgentIds.filter((id) => id !== agentId), agentId]
				: sidebar.pinnedAgentIds.filter((id) => id !== agentId)
		}));
	}

	setWidgets(widgets: Widget[]): Promise<void> {
		return this.doc.change((layout) => ({ ...layout, home: { ...layout.home, widgets } }));
	}

	/** Loads the document and follows `preferences.updated`; returns the cleanup. */
	start(hub: Pick<RealtimeHub, 'on' | 'onResynced'>): () => void {
		const off = this.doc.follow(hub);
		void this.doc.load();
		return off;
	}
}

export const layout = new LayoutState();
