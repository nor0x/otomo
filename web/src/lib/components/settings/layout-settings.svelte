<script lang="ts">
	import { ArrowDown, ArrowUp, GripVertical, PinOff } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { navItems } from '#lib/components/shell/nav.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import {
		defaultLayout,
		isKnownNavItem,
		layout,
		layoutLimits,
		moveNavItem,
		navItemIds,
		placeNavItem,
		setNavItemShown,
		type Layout,
		type NavItemId
	} from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// Settings → Layout (spec 20 §6.1, §6.2): which sidebar items show and in which order (drag or move), the collapsed
	// sidebar, pinned agents, and a reset of the dashboard (which is edited on the overview itself). Each change saves
	// at once to the `layout` preference.

	const labels = new Map(navItems.map((item) => [item.id, item]));
	const select = 'h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';

	const sidebar = $derived(layout.value.sidebar);
	// Shown items in the user's order, then the hidden ones in the default order.
	const rows = $derived([
		...layout.navItems.map((id) => ({ id, shown: true })),
		...navItemIds.filter((id) => !sidebar.items.includes(id)).map((id) => ({ id, shown: false }))
	]);
	const shownCount = $derived(layout.navItems.length);

	const agents = createQuery(() => ({
		queryKey: queryKeys.agents(),
		queryFn: () => listAgents()
	}));
	const byId = $derived(new Map((agents.data ?? []).map((a) => [a.id, a])));
	const unpinned = $derived((agents.data ?? []).filter((a) => !layout.isPinned(a.id)));
	let pick = $state('');
	let dragId = $state<NavItemId | null>(null);

	function save(change: (sidebar: Layout['sidebar']) => Layout['sidebar']) {
		layout.changeSidebar(change).then(
			() => toast.success(t('settings.saved'), { id: 'layout-saved' }),
			() => toast.error(layout.doc.error ?? t('settings.saveFailed'))
		);
	}

	function drop(target: NavItemId) {
		const id = dragId;
		dragId = null;
		if (!id || id === target) return;
		const visible = layout.navItems;
		const from = visible.indexOf(id);
		const to = visible.indexOf(target);
		const before = from < to ? (visible[to + 1] ?? null) : target;
		save((s) => ({ ...s, items: placeNavItem(s.items, id, before) }));
	}

	function pin() {
		if (!pick) return;
		const id = pick;
		pick = '';
		layout.setPinned(id, true).then(
			() => toast.success(t('settings.saved'), { id: 'layout-saved' }),
			() => toast.error(layout.doc.error ?? t('settings.saveFailed'))
		);
	}

	function resetDashboard() {
		layout.setWidgets(defaultLayout().home.widgets).then(
			() => toast.success(t('layout.saved'), { id: 'layout-saved' }),
			() => toast.error(layout.doc.error ?? t('settings.saveFailed'))
		);
	}
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="layout-settings">
	<div class="flex flex-col gap-1">
		<h2 class="text-base font-semibold">{t('layout.sidebar')}</h2>
		<p class="text-sm text-muted-foreground">{t('layout.sidebar.body')}</p>
	</div>
	<ul class="flex flex-col divide-y rounded-md border" data-testid="sidebar-items">
		{#each rows as row, index (row.id)}
			{@const item = labels.get(row.id)}
			<li
				class={cn(
					'flex items-center gap-2 px-2 py-1.5',
					dragId === row.id && 'opacity-50',
					!row.shown && 'text-muted-foreground'
				)}
				data-testid="sidebar-item"
				data-id={row.id}
				data-shown={row.shown}
				ondragover={(event) => row.shown && dragId && event.preventDefault()}
				ondrop={(event) => {
					event.preventDefault();
					drop(row.id);
				}}
			>
				<span
					class={cn('rounded p-1 text-muted-foreground', row.shown ? 'cursor-grab' : 'invisible')}
					draggable={row.shown}
					role="button"
					tabindex="-1"
					aria-label={t('layout.drag')}
					ondragstart={(event) => {
						event.dataTransfer?.setData('text/plain', row.id);
						dragId = row.id;
					}}
					ondragend={() => (dragId = null)}
				>
					<GripVertical class="size-4" />
				</span>
				<label class="flex min-w-0 flex-1 items-center gap-2 text-sm">
					<input
						type="checkbox"
						checked={row.shown}
						data-testid="sidebar-show-{row.id}"
						onchange={(event) =>
							save((s) => ({
								...s,
								items: setNavItemShown(s.items, row.id, event.currentTarget.checked)
							}))}
					/>
					{#if item}<item.icon class="size-4 shrink-0" />{/if}
					<span class="truncate">{item ? t(item.label) : row.id}</span>
				</label>
				{#if row.shown}
					<Button
						variant="ghost"
						size="icon"
						disabled={index === 0}
						aria-label={t('layout.moveUp')}
						title={t('layout.moveUp')}
						data-testid="sidebar-up-{row.id}"
						onclick={() => save((s) => ({ ...s, items: moveNavItem(s.items, row.id, -1) }))}
					>
						<ArrowUp />
					</Button>
					<Button
						variant="ghost"
						size="icon"
						disabled={index === shownCount - 1}
						aria-label={t('layout.moveDown')}
						title={t('layout.moveDown')}
						data-testid="sidebar-down-{row.id}"
						onclick={() => save((s) => ({ ...s, items: moveNavItem(s.items, row.id, 1) }))}
					>
						<ArrowDown />
					</Button>
				{/if}
			</li>
		{/each}
		{#each sidebar.items.filter((id) => !isKnownNavItem(id)) as id (id)}
			<li class="px-3 py-1.5 text-xs text-muted-foreground">{t('layout.unknownItem', { id })}</li>
		{/each}
	</ul>
	<label class="flex items-center gap-2 text-sm">
		<input
			type="checkbox"
			checked={sidebar.collapsed}
			data-testid="sidebar-collapsed"
			onchange={(event) => save((s) => ({ ...s, collapsed: event.currentTarget.checked }))}
		/>
		{t('layout.collapsed')}
	</label>
</Card>

<Card class="flex flex-col gap-4 p-5" data-testid="pinned-settings">
	<div class="flex flex-col gap-1">
		<h2 class="text-base font-semibold">{t('layout.pinned')}</h2>
		<p class="text-sm text-muted-foreground">{t('layout.pinned.body')}</p>
	</div>
	{#if sidebar.pinnedAgentIds.length}
		<ul class="flex flex-col divide-y rounded-md border">
			{#each sidebar.pinnedAgentIds as id (id)}
				{@const agent = byId.get(id)}
				<li class="flex items-center gap-3 px-3 py-2" data-testid="pinned-row" data-agent={id}>
					{#if agent}<AgentAvatar
							seed={agent.appearance.avatarSeed}
							agentId={agent.id}
							size={28}
						/>{/if}
					<span class="min-w-0 flex-1 truncate text-sm">
						{agent?.name ?? t('layout.pinned.missing')}
					</span>
					<Button
						variant="ghost"
						size="sm"
						onclick={() => void layout.setPinned(id, false).catch(() => {})}
					>
						<PinOff />{t('layout.unpin')}
					</Button>
				</li>
			{/each}
		</ul>
	{/if}
	{#if sidebar.pinnedAgentIds.length < layoutLimits.pinnedAgents && unpinned.length}
		<div class="flex flex-wrap items-end gap-2">
			<div class="flex min-w-48 flex-1 flex-col gap-1.5">
				<Label for="pin-agent">{t('layout.pinAgent')}</Label>
				<select id="pin-agent" class={select} bind:value={pick} data-testid="pin-agent">
					<option value="" disabled>{t('layout.option.choose')}</option>
					{#each unpinned as agent (agent.id)}
						<option value={agent.id}>{agent.name}</option>
					{/each}
				</select>
			</div>
			<Button variant="outline" disabled={!pick} onclick={pin} data-testid="pin-agent-add">
				{t('layout.pin')}
			</Button>
		</div>
	{/if}
</Card>

<Card class="flex flex-col gap-3 p-5" data-testid="dashboard-settings">
	<div class="flex flex-col gap-1">
		<h2 class="text-base font-semibold">{t('layout.dashboard')}</h2>
		<p class="text-sm text-muted-foreground">{t('layout.dashboard.body')}</p>
	</div>
	<div class="flex flex-wrap gap-2">
		<Button href="/" variant="outline">{t('layout.dashboard.open')}</Button>
		<Button variant="ghost" onclick={resetDashboard} data-testid="dashboard-reset">
			{t('layout.dashboard.reset')}
		</Button>
	</div>
</Card>
