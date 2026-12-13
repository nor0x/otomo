<script lang="ts">
	import { LogOut, Search } from '@lucide/svelte';
	import Kbd from '#lib/components/ui/kbd.svelte';
	import ConnectionIndicator from '#lib/components/common/connection-indicator.svelte';
	import type { HubStatus } from '#lib/realtime/hub.svelte.ts';
	import { session } from '#lib/state/session.svelte.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import NotificationBell from '#lib/components/inputs/notification-bell.svelte';
	import NavList from './nav-list.svelte';

	let {
		status,
		onsignout,
		onnavigate
	}: { status: HubStatus; onsignout: () => void; onnavigate?: () => void } = $props();

	const isMac = typeof navigator !== 'undefined' && /Mac|iPhone|iPad/.test(navigator.platform);
</script>

<div class="flex h-full flex-col gap-3 p-3">
	<div class="flex items-center gap-2 px-2 pt-1">
		<span class="flex-1 text-lg font-semibold tracking-tight">{t('app.name')}</span>
		<NotificationBell />
	</div>

	<button
		type="button"
		class="flex items-center gap-2 rounded-md border bg-background px-3 py-1.5 text-sm text-muted-foreground hover:bg-muted"
		onclick={() => (shell.paletteOpen = true)}
	>
		<Search class="size-4" />
		<span class="flex-1 truncate text-left">{t('shell.search')}</span>
		<Kbd>{isMac ? '⌘' : 'Ctrl'}</Kbd><Kbd>K</Kbd>
	</button>

	<nav aria-label={t('nav.main')} class="flex-1 overflow-y-auto">
		<NavList {onnavigate} />
	</nav>

	<div class="flex flex-col gap-2 border-t px-2 pt-3">
		<ConnectionIndicator {status} />
		<div class="flex items-center justify-between gap-2">
			<span class="truncate text-sm" data-testid="user-name">{session.me?.displayName}</span>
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
