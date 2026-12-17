import type { Component } from 'svelte';
import {
	Bot,
	BookOpen,
	CalendarClock,
	ChartColumn,
	FileStack,
	House,
	Inbox,
	Library,
	ScrollText,
	Settings,
	Sparkles
} from '@lucide/svelte';
import type { MessageKey } from '#lib/i18n/t.ts';
import type { ShortcutId } from '#lib/state/layout.svelte.ts';

export type PageId =
	| 'room'
	| 'inbox'
	| 'agents'
	| 'artifacts'
	| 'jobs'
	| 'knowledge'
	| 'skills'
	| 'usage'
	| 'logs'
	| 'settings';

export interface NavItem {
	id: PageId;
	href: string;
	label: MessageKey;
	icon: Component;
}

/** Every page of the app's navigation, for the command palette and the Library. */
export const navItems: NavItem[] = [
	{ id: 'room', href: '/', label: 'nav.room', icon: House },
	{ id: 'inbox', href: '/inbox', label: 'nav.inbox', icon: Inbox },
	{ id: 'agents', href: '/agents', label: 'nav.agents', icon: Bot },
	{ id: 'artifacts', href: '/artifacts', label: 'nav.artifacts', icon: FileStack },
	{ id: 'jobs', href: '/jobs', label: 'nav.jobs', icon: CalendarClock },
	{ id: 'knowledge', href: '/knowledge', label: 'nav.knowledge', icon: BookOpen },
	{ id: 'skills', href: '/skills', label: 'nav.skills', icon: Sparkles },
	{ id: 'usage', href: '/usage', label: 'nav.usage', icon: ChartColumn },
	{ id: 'logs', href: '/logs', label: 'nav.logs', icon: ScrollText },
	{ id: 'settings', href: '/settings', label: 'nav.settings', icon: Settings }
];

const byId = new Map(navItems.map((item) => [item.id as string, item]));

export const settingsItem = byId.get('settings')!;

/** The Library's pages (spec 23 §7.7); until AF-11 adds its page, the Library is a menu of them. */
export const libraryItems = navItems.filter((item) =>
	['agents', 'artifacts', 'knowledge', 'skills', 'jobs', 'usage', 'logs'].includes(item.id)
);

/** The Library shortcut: no page of its own yet, it opens `libraryItems`. */
export const libraryShortcut = {
	id: 'library' as const,
	label: 'nav.library' as MessageKey,
	icon: Library
};

export type RailShortcut = NavItem | typeof libraryShortcut;

/** The rail's shortcuts from the `layout` preference (spec 23 §4.5), in the user's order. */
export function railShortcuts(ids: readonly ShortcutId[]): RailShortcut[] {
	return ids.flatMap((id): RailShortcut[] => {
		if (id === 'library') return [libraryShortcut];
		const item = byId.get(id);
		return item ? [item] : [];
	});
}

/** The label of a page or shortcut, by id. */
export function labelOf(id: string): MessageKey | undefined {
	return id === 'library' ? libraryShortcut.label : byId.get(id)?.label;
}

export function isActive(href: string, pathname: string): boolean {
	return href === '/' ? pathname === '/' : pathname === href || pathname.startsWith(`${href}/`);
}
