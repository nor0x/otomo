<script lang="ts">
	import { LogOut, PanelLeftClose, PanelLeftOpen, Search } from '@lucide/svelte';
	import Kbd from '#lib/components/ui/kbd.svelte';
	import ConnectionIndicator from '#lib/components/common/connection-indicator.svelte';
	import type { HubStatus } from '#lib/realtime/hub.svelte.ts';
	import { session } from '#lib/state/session.svelte.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import NotificationBell from '#lib/components/inputs/notification-bell.svelte';
	import { cn } from '#lib/utils.ts';
	import NavList from './nav-list.svelte';

	let {
		status,
		onsignout,
		onnavigate,
		compact = false,
		oncollapse
	}: {
		status: HubStatus;
		onsignout: () => void;
		onnavigate?: () => void;
		/** The collapsed desktop sidebar (the `layout` preference, spec 20): icons only. */
		compact?: boolean;
		/** Collapses or expands the desktop sidebar; the sheet on smaller screens has no toggle. */
		oncollapse?: () => void;
	} = $props();

	const isMac = typeof navigator !== 'undefined' && /Mac|iPhone|iPad/.test(navigator.platform);
</script>

<div class={cn('flex h-full flex-col gap-3 p-3', compact && 'items-stretch px-2')}>
	<div class={cn('flex items-center gap-2 px-2 pt-1', compact && 'flex-col px-0')}>
		{#if !compact}
			<span class="flex-1 text-lg font-semibold tracking-tight">{t('app.name')}</span>
		{/if}
		<NotificationBell />
		{#if oncollapse}
			<button
				type="button"
				class="rounded-md p-1.5 text-muted-foreground hover:bg-muted hover:text-foreground"
				aria-label={compact ? t('layout.expandSidebar') : t('layout.collapseSidebar')}
				title={compact ? t('layout.expandSidebar') : t('layout.collapseSidebar')}
				aria-pressed={compact}
				data-testid="sidebar-collapse"
				onclick={oncollapse}
			>
				{#if compact}<PanelLeftOpen class="size-4" />{:else}<PanelLeftClose class="size-4" />{/if}
			</button>
		{/if}
	</div>

	<button
		type="button"
		class={cn(
			'flex items-center gap-2 rounded-md border bg-background px-3 py-1.5 text-sm text-muted-foreground hover:bg-muted',
			compact && 'justify-center px-0'
		)}
		aria-label={compact ? t('shell.search') : undefined}
		title={compact ? t('shell.search') : undefined}
		onclick={() => (shell.paletteOpen = true)}
	>
		<Search class="size-4" />
		{#if !compact}
			<span class="flex-1 truncate text-left">{t('shell.search')}</span>
			<Kbd>{isMac ? '⌘' : 'Ctrl'}</Kbd><Kbd>K</Kbd>
		{/if}
	</button>

	<nav aria-label={t('nav.main')} class="flex-1 overflow-y-auto">
		<NavList {onnavigate} {compact} />
	</nav>

	<div class={cn('flex flex-col gap-2 border-t px-2 pt-3', compact && 'items-center px-0')}>
		<ConnectionIndicator {status} {compact} />
		<div class="flex items-center justify-between gap-2">
			{#if !compact}
				<span class="truncate text-sm" data-testid="user-name">{session.me?.displayName}</span>
			{/if}
			<button
				type="button"
				class="rounded-md p-1.5 text-muted-foreground hover:bg-muted hover:text-foreground"
				title={t('shell.signOut')}
				aria-label={t('shell.signOut')}
				onclick={onsignout}
			>
				<LogOut class="size-4" />
			</button>
		</div>
	</div>
</div>
