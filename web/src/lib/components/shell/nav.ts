import type { Component } from 'svelte';
import {
	Bot,
	BookOpen,
	CalendarClock,
	ChartColumn,
	FileStack,
	House,
	Inbox,
	ScrollText,
	Settings,
	Sparkles
} from '@lucide/svelte';
import type { MessageKey } from '#lib/i18n/t.ts';
import type { NavItemId } from '#lib/state/layout.svelte.ts';

export interface NavItem {
	/** The id in the `layout` preference (spec 20); Settings always shows. */
	id: NavItemId | 'settings';
	href: string;
	label: MessageKey;
	icon: Component;
}

export const navItems: NavItem[] = [
	{ id: 'overview', href: '/', label: 'nav.overview', icon: House },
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

const byId = new Map(navItems.map((item) => [item.id, item]));

/** The sidebar's items: the user's choice and order from the `layout` preference, then Settings. */
export function sidebarItems(ids: readonly NavItemId[]): NavItem[] {
	return [...ids.map((id) => byId.get(id)!), byId.get('settings')!];
}

/** Bottom tabs on phones (spec 19 §6.2); the rest is under "More". */
export const tabItems = navItems.filter((item) => ['/', '/inbox', '/agents'].includes(item.href));

export function isActive(href: string, pathname: string): boolean {
	return href === '/' ? pathname === '/' : pathname === href || pathname.startsWith(`${href}/`);
}
