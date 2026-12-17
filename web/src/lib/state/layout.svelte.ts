import type { RealtimeHub } from '#lib/realtime/hub.svelte.ts';
import { PreferenceDoc, type PreferenceApi } from './preference-doc.svelte.ts';

// The `layout` preference, version 2 (spec 23 §4.5): the rail (order of its agents, expanded or not, shortcuts below
// the agents), the room's options, and the widgets of the board below the room. The server validates it against
// layout.schema.json and upgrades version 1 documents; this module keeps what it does not know (widget types or
// shortcuts of a newer server) so a save never drops them, and only shows what it knows (spec 20 §6.2).

/** Pages the rail can show below the agents, in their default order; Settings always shows. */
export const shortcutIds = [
	'inbox',
	'library',
	'artifacts',
	'jobs',
	'knowledge',
	'skills',
	'usage',
	'logs'
] as const;
export type ShortcutId = (typeof shortcutIds)[number];

/** Items of the navigation: the overview and the agents always show, then the shortcuts. */
export type NavItemId = 'overview' | 'agents' | ShortcutId;

export const widgetTypes = [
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
	railAgents: 200,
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
	version: 2;
	rail: { agentIds: string[]; expanded: boolean; shortcuts: string[] };
	room: { showResting: boolean; board: boolean };
	home: { widgets: Widget[] };
}

/** What each widget type needs: its default size and the options it cannot do without. */
export const widgetCatalog: Record<
	WidgetType,
	{ size: WidgetSize; required: (keyof WidgetOptions)[]; configurable: boolean }
> = {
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

export function isKnownShortcut(item: string): item is ShortcutId {
	return (shortcutIds as readonly string[]).includes(item);
}

/** The server's default (PreferenceSchemas.Default): inbox and library in the rail, the default board. */
export function defaultLayout(): Layout {
	return {
		version: 2,
		rail: { agentIds: [], expanded: false, shortcuts: ['inbox', 'library'] },
		room: { showResting: false, board: true },
		home: {
			widgets: [
				{ id: 'jobs', type: 'upcomingJobs', size: 'md' },
				{ id: 'artifacts', type: 'pinnedArtifacts', size: 'md' },
				{ id: 'usage', type: 'usage', size: 'sm' }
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
 * Reads a stored layout leniently. Widgets and shortcuts of unknown types are kept (they belong to a newer server and
 * the server checks them), but entries that are not even shaped like one are dropped. The server upgrades version 1
 * documents, so anything else is read as version 2.
 */
export function normalizeLayout(value: unknown): Layout {
	const d = defaultLayout();
	if (!isRecord(value)) return d;
	const rail = isRecord(value.rail) ? value.rail : {};
	const room = isRecord(value.room) ? value.room : {};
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
		version: 2,
		rail: {
			agentIds: strings(rail.agentIds) ?? [],
			expanded: rail.expanded === true,
			shortcuts: strings(rail.shortcuts) ?? d.rail.shortcuts
		},
		room: {
			showResting: room.showResting === true,
			board: room.board !== false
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

/** Moves a shortcut up or down among the shortcuts this client knows. */
export function moveShortcut(items: readonly string[], id: string, delta: number): string[] {
	const visible = items.filter(isKnownShortcut);
	const from = visible.indexOf(id as ShortcutId);
	const to = from + delta;
	if (from < 0 || to < 0 || to >= visible.length) return [...items];
	const swap = visible[to];
	return items.map((item) => (item === id ? swap : item === swap ? id : item));
}

/** Moves a shortcut in front of `beforeId` (to the end when null), for drag and drop. */
export function placeShortcut(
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

/** Shows or hides a shortcut; a shown one goes back where the default order puts it. */
export function setShortcutShown(
	items: readonly string[],
	id: ShortcutId,
	shown: boolean
): string[] {
	if (!shown) return items.filter((item) => item !== id);
	if (items.includes(id)) return [...items];
	const order = shortcutIds.indexOf(id);
	const next = [...items];
	const at = next.findIndex((item) => isKnownShortcut(item) && shortcutIds.indexOf(item) > order);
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

	/** The shortcuts this client knows, in the user's order. */
	get shortcuts(): ShortcutId[] {
		return this.value.rail.shortcuts.filter(isKnownShortcut);
	}

	/** The navigation: the overview and the agents, then the shortcuts. */
	get navItems(): NavItemId[] {
		return ['overview', 'agents', ...this.shortcuts];
	}

	/** Agents placed in the rail, in order. */
	get railAgentIds(): string[] {
		return this.value.rail.agentIds;
	}

	get expanded(): boolean {
		return this.value.rail.expanded;
	}

	get room(): Layout['room'] {
		return this.value.room;
	}

	isInRail(agentId: string): boolean {
		return this.railAgentIds.includes(agentId);
	}

	change(mutate: (layout: Layout) => Layout): Promise<void> {
		return this.doc.change(mutate);
	}

	changeRail(mutate: (rail: Layout['rail']) => Layout['rail']): Promise<void> {
		return this.doc.change((layout) => ({ ...layout, rail: mutate({ ...layout.rail }) }));
	}

	changeRoom(mutate: (room: Layout['room']) => Layout['room']): Promise<void> {
		return this.doc.change((layout) => ({ ...layout, room: mutate({ ...layout.room }) }));
	}

	setExpanded(expanded: boolean): Promise<void> {
		return this.changeRail((rail) => ({ ...rail, expanded }));
	}

	/** Places an agent at the end of the rail's order, or takes it out of the order. */
	setInRail(agentId: string, inRail: boolean): Promise<void> {
		return this.changeRail((rail) => ({
			...rail,
			agentIds: inRail
				? [...rail.agentIds.filter((id) => id !== agentId), agentId]
				: rail.agentIds.filter((id) => id !== agentId)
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
