<script lang="ts">
	import { tick } from 'svelte';
	import { House, LogOut, PanelLeftClose, PanelLeftOpen, Plus, Search } from '@lucide/svelte';
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import { useQueryClient } from '@tanstack/svelte-query';
	import ConnectionIndicator from '#lib/components/common/connection-indicator.svelte';
	import { refreshAgentsOnEvents } from '#lib/components/agents/agent-events.ts';
	import NotificationBell from '#lib/components/inputs/notification-bell.svelte';
	import Menu from '#lib/components/ui/menu.svelte';
	import type { HubStatus } from '#lib/realtime/hub.svelte.ts';
	import { inbox } from '#lib/state/inbox.svelte.ts';
	import { layout, moveInOrder, placeShortcut } from '#lib/state/layout.svelte.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import RailAgent from './rail-agent.svelte';
	import { useRailAgents } from './rail-agents.svelte.ts';
	import { isActive, libraryItems, railShortcuts, settingsItem } from './nav.ts';

	// The rail (spec 23 §7.1, D63): the room, every agent in the user's order, "New agent", the shortcuts and Settings.
	// Agents reorder by dragging or with Alt+↑/↓ on a focused avatar; the order saves to `layout.rail.agentIds`.

	let {
		status,
		onsignout,
		expanded,
		ontoggle,
		toggleLabel,
		cards = true,
		onnavigate
	}: {
		status: HubStatus;
		onsignout: () => void;
		expanded: boolean;
		ontoggle: () => void;
		toggleLabel: string;
		cards?: boolean;
		onnavigate?: () => void;
	} = $props();

	refreshAgentsOnEvents(useQueryClient());
	const agents = useRailAgents();
	const shortcuts = $derived(railShortcuts(layout.shortcuts));
	const ids = $derived(agents.list.map((entry) => entry.agent.id));

	let list = $state<HTMLUListElement>();
	let dragId = $state<string | null>(null);
	let announcement = $state('');

	function save(order: string[], movedId: string) {
		const entry = agents.list.find((e) => e.agent.id === movedId);
		announcement = t('rail.moved', {
			name: entry?.agent.name ?? '',
			position: order.indexOf(movedId) + 1,
			count: order.length
		});
		void layout.setRailOrder(order).catch(() => {});
	}

	async function move(id: string, delta: -1 | 1) {
		const order = moveInOrder(ids, id, delta);
		if (order.indexOf(id) === ids.indexOf(id)) return;
		save(order, id);
		// Keyed blocks move the element, which loses the focus in some browsers.
		await tick();
		list
			?.querySelector<HTMLElement>(`[data-agent="${id}"] [data-testid="rail-agent-link"]`)
			?.focus();
	}

	function drop(target: string) {
		const id = dragId;
		dragId = null;
		if (!id || id === target) return;
		const from = ids.indexOf(id);
		const to = ids.indexOf(target);
		save(placeShortcut(ids, id, from < to ? (ids[to + 1] ?? null) : target), id);
	}

	const isMac = typeof navigator !== 'undefined' && /Mac|iPhone|iPad/.test(navigator.platform);
	const itemClass = (active: boolean) =>
		cn(
			'flex items-center gap-3 rounded-md py-1.5 text-sm text-muted-foreground transition-colors hover:bg-muted hover:text-foreground',
			expanded ? 'mx-2 px-3' : 'mx-auto w-14 justify-center',
			active && 'bg-accent font-medium text-accent-foreground hover:bg-accent'
		);
</script>

<div class="flex h-full flex-col gap-2 py-3" data-rail>
	<div class={cn('flex items-center gap-1', expanded ? 'px-3' : 'flex-col px-2')}>
		<a
			href="/"
			onclick={onnavigate}
			aria-current={page.url.pathname === '/' ? 'page' : undefined}
			aria-label={expanded ? undefined : t('nav.room')}
			title={t('nav.room')}
			data-nav="room"
			class={cn(
				'flex items-center rounded-md px-2 py-1 text-lg font-semibold tracking-tight hover:bg-muted',
				expanded && 'flex-1',
				page.url.pathname === '/' && 'text-primary'
			)}
		>
			{#if expanded}
				{t('app.name')}<span class="sr-only"> · {t('nav.room')}</span>
			{:else}
				<House class="size-5" />
			{/if}
		</a>
		<button
			type="button"
			class="rounded-md p-1.5 text-muted-foreground hover:bg-muted hover:text-foreground"
			aria-label={toggleLabel}
			title={toggleLabel}
			aria-expanded={expanded}
			data-testid="rail-toggle"
			onclick={ontoggle}
		>
			{#if expanded}<PanelLeftClose class="size-4" />{:else}<PanelLeftOpen class="size-4" />{/if}
		</button>
	</div>

	<nav aria-label={t('rail.agents')} class="min-h-0 flex-1 overflow-x-hidden overflow-y-auto">
		<ul bind:this={list} class="flex flex-col gap-1" data-testid="rail-agents">
			{#each agents.list as entry (entry.agent.id)}
				<RailAgent
					{entry}
					{expanded}
					{cards}
					{onnavigate}
					dragging={dragId !== null}
					dimmed={dragId === entry.agent.id}
					active={isActive(`/agents/${entry.agent.id}`, page.url.pathname)}
					onmove={(delta: -1 | 1) => void move(entry.agent.id, delta)}
					ondragstart={(event: DragEvent) => {
						event.dataTransfer?.setData('text/plain', entry.agent.id);
						if (event.dataTransfer) event.dataTransfer.effectAllowed = 'move';
						dragId = entry.agent.id;
					}}
					ondragend={() => (dragId = null)}
					ondragover={(event: DragEvent) => {
						if (dragId) event.preventDefault();
					}}
					ondrop={(event: DragEvent) => {
						event.preventDefault();
						drop(entry.agent.id);
					}}
				/>
			{/each}
			<li>
				<a
					href="/agents/new"
					onclick={onnavigate}
					aria-label={expanded ? undefined : t('rail.newAgent')}
					title={t('rail.newAgent')}
					data-testid="rail-new-agent"
					class={itemClass(page.url.pathname === '/agents/new')}
				>
					<span
						class="flex size-8 shrink-0 items-center justify-center rounded-full border border-dashed"
					>
						<Plus class="size-4" />
					</span>
					{#if expanded}<span>{t('rail.newAgent')}</span>{/if}
				</a>
			</li>
		</ul>
		<p class="sr-only" aria-live="polite">{announcement}</p>
	</nav>

	<nav aria-label={t('nav.main')} class="flex flex-col gap-1 border-t pt-2">
		<ul class="flex flex-col gap-0.5" data-testid="nav-items">
			{#each shortcuts as item (item.id)}
				<li>
					{#if item.id === 'library'}
						<Menu
							side="top"
							align="start"
							items={libraryItems.map((page) => ({
								label: t(page.label),
								icon: page.icon,
								onselect: () => {
									onnavigate?.();
									void goto(page.href);
								}
							}))}
						>
							{#snippet trigger({ props })}
								<button
									{...props}
									type="button"
									aria-label={expanded ? undefined : t(item.label)}
									title={expanded ? undefined : t(item.label)}
									data-nav="library"
									class={cn(itemClass(false), 'w-[calc(100%-1rem)]', !expanded && 'w-14')}
								>
									<item.icon class="size-4 shrink-0" />
									{#if expanded}<span class="flex-1 text-left">{t(item.label)}</span>{/if}
								</button>
							{/snippet}
						</Menu>
					{:else}
						{@const active = isActive(item.href, page.url.pathname)}
						<a
							href={item.href}
							onclick={onnavigate}
							aria-current={active ? 'page' : undefined}
							aria-label={expanded ? undefined : t(item.label)}
							title={expanded ? undefined : t(item.label)}
							data-nav={item.id}
							class={itemClass(active)}
						>
							<span class="relative">
								<item.icon class="size-4 shrink-0" />
								{#if !expanded && item.id === 'inbox' && inbox.pending > 0}
									<span class="absolute -top-1 -right-1.5 size-2 rounded-full bg-primary"></span>
								{/if}
							</span>
							{#if expanded}
								<span class="flex-1">{t(item.label)}</span>
								{#if item.id === 'inbox' && inbox.pending > 0}
									<span
										class="rounded-full bg-primary px-1.5 text-xs leading-5 font-medium text-primary-foreground"
										data-testid="inbox-badge"
										aria-label={t('inbox.badge', { count: inbox.pending })}
									>
										{inbox.pending}
									</span>
								{/if}
							{/if}
						</a>
					{/if}
				</li>
			{/each}
			<li>
				{#if settingsItem}
					{@const active = isActive(settingsItem.href, page.url.pathname)}
					<a
						href={settingsItem.href}
						onclick={onnavigate}
						aria-current={active ? 'page' : undefined}
						aria-label={expanded ? undefined : t(settingsItem.label)}
						title={expanded ? undefined : t(settingsItem.label)}
						data-nav="settings"
						class={itemClass(active)}
					>
						<settingsItem.icon class="size-4 shrink-0" />
						{#if expanded}<span class="flex-1">{t(settingsItem.label)}</span>{/if}
					</a>
				{/if}
			</li>
		</ul>
	</nav>

	<div class={cn('flex items-center gap-1 border-t pt-2', expanded ? 'px-3' : 'flex-col px-2')}>
		<button
			type="button"
			class="rounded-md p-1.5 text-muted-foreground hover:bg-muted hover:text-foreground"
			aria-label={t('shell.search')}
			title={`${t('shell.search')} (${isMac ? '⌘' : 'Ctrl'}+K)`}
			onclick={() => (shell.paletteOpen = true)}
		>
			<Search class="size-4" />
		</button>
		<NotificationBell />
		<div class={cn('flex items-center', expanded && 'flex-1 justify-center')}>
			<ConnectionIndicator {status} compact={!expanded} />
		</div>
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
