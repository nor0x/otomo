<script lang="ts">
	import { ArrowDown, ArrowUp, GripVertical, PinOff } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { hasPage, navItems } from '#lib/components/shell/nav.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import {
		defaultLayout,
		isKnownShortcut,
		layout,
		layoutLimits,
		placeShortcut,
		setShortcutShown,
		shortcutIds,
		type Layout,
		type ShortcutId
	} from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// Settings → Layout (spec 20 §6.1, §6.2; layout version 2 of spec 23 §4.5): which shortcuts show below the
	// overview and the agents and in which order (drag or move), the collapsed sidebar (the rail not expanded), the
	// agents placed in it, the room's options, and a reset of the board. Each change saves at once to the `layout`
	// preference. AF-06 turns the sidebar into the rail.

	const labels = new Map(navItems.map((item) => [item.id, item]));
	const select = 'h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';

	const rail = $derived(layout.value.rail);
	// Shortcuts with a page: shown ones in the user's order, then the hidden ones in the default order.
	const shown = $derived(layout.shortcuts.filter(hasPage));
	const rows = $derived([
		...shown.map((id) => ({ id, shown: true })),
		...shortcutIds
			.filter((id) => hasPage(id) && !rail.shortcuts.includes(id))
			.map((id) => ({ id, shown: false }))
	]);
	const shownCount = $derived(shown.length);

	const agents = createQuery(() => ({
		queryKey: queryKeys.agents(),
		queryFn: () => listAgents()
	}));
	const byId = $derived(new Map((agents.data ?? []).map((a) => [a.id, a])));
	const unpinned = $derived((agents.data ?? []).filter((a) => !layout.isInRail(a.id)));
	let pick = $state('');
	let dragId = $state<ShortcutId | null>(null);

	function save(change: (rail: Layout['rail']) => Layout['rail']) {
		layout.changeRail(change).then(
			() => toast.success(t('settings.saved'), { id: 'layout-saved' }),
			() => toast.error(layout.doc.error ?? t('settings.saveFailed'))
		);
	}

	function saveRoom(change: Partial<Layout['room']>) {
		layout
			.changeRoom((room) => ({ ...room, ...change }))
			.then(
				() => toast.success(t('settings.saved'), { id: 'layout-saved' }),
				() => toast.error(layout.doc.error ?? t('settings.saveFailed'))
			);
	}

	/** Moves a shortcut past its shown neighbour (one without a page, such as Library before AF-11, is skipped). */
	function move(id: ShortcutId, delta: -1 | 1) {
		const at = shown.indexOf(id);
		const before = delta < 0 ? shown[at - 1] : (shown[at + 2] ?? null);
		if (before === undefined || (delta > 0 && at + 1 >= shown.length)) return;
		save((r) => ({ ...r, shortcuts: placeShortcut(r.shortcuts, id, before) }));
	}

	function drop(target: ShortcutId) {
		const id = dragId;
		dragId = null;
		if (!id || id === target) return;
		const visible = shown;
		const from = visible.indexOf(id);
		const to = visible.indexOf(target);
		const before = from < to ? (visible[to + 1] ?? null) : target;
		save((r) => ({ ...r, shortcuts: placeShortcut(r.shortcuts, id, before) }));
	}

	function pin() {
		if (!pick) return;
		const id = pick;
		pick = '';
		layout.setInRail(id, true).then(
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
						onchange={(event) => {
							// Read now: the change is applied again when it is saved, after the event.
							const checked = event.currentTarget.checked;
							save((r) => ({ ...r, shortcuts: setShortcutShown(r.shortcuts, row.id, checked) }));
						}}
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
						onclick={() => move(row.id, -1)}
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
						onclick={() => move(row.id, 1)}
					>
						<ArrowDown />
					</Button>
				{/if}
			</li>
		{/each}
		{#each rail.shortcuts.filter((id) => !isKnownShortcut(id)) as id (id)}
			<li class="px-3 py-1.5 text-xs text-muted-foreground">{t('layout.unknownItem', { id })}</li>
		{/each}
	</ul>
	<label class="flex items-center gap-2 text-sm">
		<input
			type="checkbox"
			checked={!rail.expanded}
			data-testid="sidebar-collapsed"
			onchange={(event) => {
				const collapsed = event.currentTarget.checked;
				save((r) => ({ ...r, expanded: !collapsed }));
			}}
		/>
		{t('layout.collapsed')}
	</label>
</Card>

<Card class="flex flex-col gap-4 p-5" data-testid="pinned-settings">
	<div class="flex flex-col gap-1">
		<h2 class="text-base font-semibold">{t('layout.pinned')}</h2>
		<p class="text-sm text-muted-foreground">{t('layout.pinned.body')}</p>
	</div>
	{#if rail.agentIds.length}
		<ul class="flex flex-col divide-y rounded-md border">
			{#each rail.agentIds as id (id)}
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
						onclick={() => void layout.setInRail(id, false).catch(() => {})}
					>
						<PinOff />{t('layout.unpin')}
					</Button>
				</li>
			{/each}
		</ul>
	{/if}
	{#if rail.agentIds.length < layoutLimits.railAgents && unpinned.length}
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

<Card class="flex flex-col gap-3 p-5" data-testid="room-settings">
	<div class="flex flex-col gap-1">
		<h2 class="text-base font-semibold">{t('layout.room')}</h2>
		<p class="text-sm text-muted-foreground">{t('layout.room.body')}</p>
	</div>
	<label class="flex items-center gap-2 text-sm">
		<input
			type="checkbox"
			checked={layout.room.showResting}
			data-testid="room-show-resting"
			onchange={(event) => saveRoom({ showResting: event.currentTarget.checked })}
		/>
		{t('layout.room.showResting')}
	</label>
	<label class="flex items-center gap-2 text-sm">
		<input
			type="checkbox"
			checked={layout.room.board}
			data-testid="room-board"
			onchange={(event) => saveRoom({ board: event.currentTarget.checked })}
		/>
		{t('layout.room.board')}
	</label>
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
