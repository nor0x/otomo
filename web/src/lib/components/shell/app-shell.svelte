<script lang="ts">
	import type { Snippet } from 'svelte';
	import { MediaQuery } from 'svelte/reactivity';
	import { Menu, PanelRight, Search } from '@lucide/svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import ConnectionIndicator from '#lib/components/common/connection-indicator.svelte';
	import NotificationBell from '#lib/components/inputs/notification-bell.svelte';
	import type { HubStatus } from '#lib/realtime/hub.svelte.ts';
	import { layout } from '#lib/state/layout.svelte.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import BottomTabs from './bottom-tabs.svelte';
	import CommandPalette from './command-palette.svelte';
	import RightPanel from './right-panel.svelte';
	import RightPanelContent from './right-panel-content.svelte';
	import ShortcutsDialog from './shortcuts-dialog.svelte';
	import Sidebar from './sidebar.svelte';
	import { handleShortcut } from './shortcuts.ts';

	let {
		status,
		onsignout,
		children
	}: { status: HubStatus; onsignout: () => void; children: Snippet } = $props();

	// Breakpoints (spec 19 §6.2): desktop ≥ 1024 px, tablet 640–1023 px, mobile < 640 px.
	const desktop = new MediaQuery('min-width: 1024px');
	const mobile = new MediaQuery('max-width: 639.98px');

	const panelSheetOpen = $derived(shell.rightPanelOpen && !desktop.current);

	// "Skip to content" (spec 19 §6.6): the first stop of the Tab key, moving the focus past the navigation.
	let main = $state<HTMLElement>();

	function onkeydown(event: KeyboardEvent) {
		handleShortcut(event, {
			palette: () => (shell.paletteOpen = !shell.paletteOpen),
			help: () => (shell.shortcutsOpen = true)
		});
	}
</script>

<svelte:window {onkeydown} />

<button
	type="button"
	class="sr-only z-50 rounded-md bg-primary px-3 py-2 text-sm font-medium text-primary-foreground focus:not-sr-only focus:fixed focus:top-2 focus:left-2"
	data-testid="skip-to-content"
	onclick={() => main?.focus()}
>
	{t('shell.skipToContent')}
</button>

<div class="flex h-dvh overflow-hidden">
	<aside
		class={cn('hidden shrink-0 border-r bg-surface lg:block', layout.collapsed ? 'w-16' : 'w-64')}
		data-testid="sidebar"
		data-collapsed={layout.collapsed}
	>
		<Sidebar
			{status}
			{onsignout}
			compact={layout.collapsed}
			oncollapse={() =>
				void layout
					.changeSidebar((sidebar) => ({ ...sidebar, collapsed: !sidebar.collapsed }))
					.catch(() => {})}
		/>
	</aside>

	<div class="flex min-w-0 flex-1 flex-col">
		<header
			class="flex items-center gap-2 border-b bg-surface px-3 py-2 pt-[max(0.5rem,env(safe-area-inset-top))] lg:hidden"
			data-testid="top-bar"
		>
			<button
				type="button"
				class="hidden rounded-md p-1.5 hover:bg-muted sm:inline-flex"
				aria-label={t('nav.menu')}
				onclick={() => (shell.navOpen = true)}
			>
				<Menu class="size-5" />
			</button>
			<span class="font-semibold">{t('app.name')}</span>
			<div class="flex-1"></div>
			<ConnectionIndicator {status} compact />
			<NotificationBell />
			<button
				type="button"
				class="rounded-md p-1.5 hover:bg-muted"
				aria-label={t('shell.search')}
				onclick={() => (shell.paletteOpen = true)}
			>
				<Search class="size-5" />
			</button>
		</header>

		<main
			bind:this={main}
			id="main"
			tabindex="-1"
			class="relative min-h-0 flex-1 overflow-y-auto focus:outline-none"
		>
			<button
				type="button"
				class="absolute top-3 right-4 z-10 hidden rounded-md p-1.5 text-muted-foreground hover:bg-muted lg:inline-flex"
				aria-label={t('shell.toggleRightPanel')}
				aria-pressed={shell.rightPanelOpen}
				onclick={() => (shell.rightPanelOpen = !shell.rightPanelOpen)}
			>
				<PanelRight class="size-4" />
			</button>
			{@render children()}
		</main>

		<BottomTabs />
	</div>

	{#if shell.rightPanelOpen && desktop.current}
		<RightPanel />
	{/if}
</div>

<Dialog bind:open={shell.navOpen} side="left" title={t('nav.main')}>
	<Sidebar {status} {onsignout} onnavigate={() => (shell.navOpen = false)} />
</Dialog>

<Dialog
	bind:open={() => panelSheetOpen, (v) => (shell.rightPanelOpen = v)}
	side={mobile.current ? 'bottom' : 'right'}
	title={t('shell.rightPanel')}
	class="flex h-[85vh] flex-col p-4"
>
	<RightPanelContent />
</Dialog>

<CommandPalette />
<ShortcutsDialog />
