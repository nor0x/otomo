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

export interface NavItem {
	href: string;
	label: MessageKey;
	icon: Component;
}

export const navItems: NavItem[] = [
	{ href: '/', label: 'nav.overview', icon: House },
	{ href: '/inbox', label: 'nav.inbox', icon: Inbox },
	{ href: '/agents', label: 'nav.agents', icon: Bot },
	{ href: '/artifacts', label: 'nav.artifacts', icon: FileStack },
	{ href: '/jobs', label: 'nav.jobs', icon: CalendarClock },
	{ href: '/knowledge', label: 'nav.knowledge', icon: BookOpen },
	{ href: '/skills', label: 'nav.skills', icon: Sparkles },
	{ href: '/usage', label: 'nav.usage', icon: ChartColumn },
	{ href: '/logs', label: 'nav.logs', icon: ScrollText },
	{ href: '/settings', label: 'nav.settings', icon: Settings }
];

/** Bottom tabs on phones (spec 19 §6.2); the rest is under "More". */
export const tabItems = navItems.filter((item) => ['/', '/inbox', '/agents'].includes(item.href));

export function isActive(href: string, pathname: string): boolean {
	return href === '/' ? pathname === '/' : pathname === href || pathname.startsWith(`${href}/`);
}
