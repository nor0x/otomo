<script lang="ts">
	import { goto } from '$app/navigation';
	import type { Snippet } from 'svelte';
	import { MediaQuery } from 'svelte/reactivity';
	import { PanelRight, Search } from '@lucide/svelte';
	import AppLogo from './app-logo.svelte';
	import { logo } from '#lib/avatars/logo.svelte.ts';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import ConnectionIndicator from '#lib/components/common/connection-indicator.svelte';
	import NotificationBell from '#lib/components/inputs/notification-bell.svelte';
	import type { HubStatus } from '#lib/realtime/hub.svelte.ts';
	import { layout } from '#lib/state/layout.svelte.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import AgentSwitcher from './agent-switcher.svelte';
	import BottomTabs from './bottom-tabs.svelte';
	import CommandPalette from './command-palette.svelte';
	import GiveToAgentDialog from '#lib/components/library/give-to-agent-dialog.svelte';
	import Rail from './rail.svelte';
	import RightPanel from './right-panel.svelte';
	import RightPanelContent from './right-panel-content.svelte';
	import ShortcutsDialog from './shortcuts-dialog.svelte';
	import { handleShortcut } from './shortcuts.ts';
	import { safeMode } from '#lib/home/safe-mode.svelte.ts';
	import { kiosk } from '#lib/home/kiosk.svelte.ts';

	let {
		status,
		onsignout,
		children
	}: { status: HubStatus; onsignout: () => void; children: Snippet } = $props();

	// Breakpoints (spec 23 §7.1): desktop ≥ 1024 px with the rail as the preference says, tablet 640–1023 px with the
	// collapsed rail (expanding it overlays the content), phones < 640 px with bottom tabs and no rail.
	const desktop = new MediaQuery('min-width: 1024px');
	const mobile = new MediaQuery('max-width: 639.98px');

	const panelSheetOpen = $derived(shell.rightPanelOpen && !desktop.current);
	const expanded = $derived(desktop.current && layout.expanded);

	function toggleRail() {
		if (desktop.current) void layout.setExpanded(!layout.expanded).catch(() => {});
		else shell.navOpen = true;
	}

	// "Skip to content" (spec 19 §6.6): the first stop of the Tab key, moving the focus past the navigation.
	let main = $state<HTMLElement>();

	function onkeydown(event: KeyboardEvent) {
		if (kiosk.on && event.key === 'Escape' && !event.defaultPrevented) {
			kiosk.leave();
			void goto('/', { replaceState: true });
			return;
		}
		handleShortcut(event, {
			palette: () => (shell.paletteOpen = !shell.paletteOpen),
			help: () => (shell.shortcutsOpen = true),
			safeMode: () => {
				safeMode.toggle();
				if (safeMode.on) void goto('/');
			}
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

<div class="flex h-dvh overflow-hidden" data-kiosk={kiosk.on || undefined}>
	<!-- Kiosk mode (spec 26 §6.5) shows the home page alone: no rail, bars or panels. -->
	<aside
		hidden={kiosk.on}
		class={cn('hidden shrink-0 border-r bg-surface sm:block', expanded ? 'w-60' : 'w-18')}
		data-testid="rail"
		data-expanded={expanded}
	>
		<Rail
			{status}
			{onsignout}
			{expanded}
			ontoggle={toggleRail}
			toggleLabel={expanded ? t('rail.collapse') : t('rail.expand')}
		/>
	</aside>

	<div class="flex min-w-0 flex-1 flex-col">
		<header
			hidden={kiosk.on}
			class="flex items-center gap-2 border-b bg-surface px-3 py-2 pt-[max(0.5rem,env(safe-area-inset-top))] sm:hidden"
			data-testid="top-bar"
		>
			<a
				href="/"
				class="flex items-center py-0.5"
				aria-label={t('app.name')}
				onclick={() => logo.shuffle()}
			>
				<AppLogo height={20} />
			</a>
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
				hidden={kiosk.on}
				class="absolute top-3 right-4 z-10 hidden rounded-md p-1.5 text-muted-foreground hover:bg-muted lg:inline-flex"
				aria-label={t('shell.toggleRightPanel')}
				aria-pressed={shell.rightPanelOpen}
				onclick={() => (shell.rightPanelOpen = !shell.rightPanelOpen)}
			>
				<PanelRight class="size-4" />
			</button>
			{@render children()}
		</main>

		{#if !kiosk.on}
			<BottomTabs />
		{/if}
	</div>

	{#if shell.rightPanelOpen && desktop.current && !kiosk.on}
		<RightPanel />
	{/if}
</div>

<Dialog bind:open={shell.navOpen} side="left" title={t('nav.main')} class="w-60">
	<Rail
		{status}
		{onsignout}
		expanded
		cards={false}
		ontoggle={() => (shell.navOpen = false)}
		toggleLabel={t('rail.collapse')}
		onnavigate={() => (shell.navOpen = false)}
	/>
</Dialog>

<GiveToAgentDialog />
<AgentSwitcher />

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
