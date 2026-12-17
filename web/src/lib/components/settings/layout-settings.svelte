<script lang="ts">
	import { ArrowDown, ArrowUp, GripVertical } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { labelOf, libraryShortcut, railShortcuts } from '#lib/components/shell/nav.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import {
		defaultLayout,
		isKnownShortcut,
		layout,
		placeShortcut,
		setShortcutShown,
		shortcutIds,
		type Layout,
		type ShortcutId
	} from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// Settings → Layout (spec 20 §6.1; the rail of spec 23 §7.1, §7.8): which shortcuts show below the agents and in
	// which order (drag or move), whether the rail is expanded, the room's options, and a reset of the board. Each
	// change saves at once to the `layout` preference. The agents' order is changed in the rail itself.

	const icons = new Map(
		[...railShortcuts(shortcutIds), libraryShortcut].map(
			(item) => [item.id as string, item.icon] as const
		)
	);

	const rail = $derived(layout.value.rail);
	// Shown shortcuts in the user's order, then the hidden ones in the default order.
	const shown = $derived(layout.shortcuts);
	const rows = $derived([
		...shown.map((id) => ({ id, shown: true })),
		...shortcutIds.filter((id) => !rail.shortcuts.includes(id)).map((id) => ({ id, shown: false }))
	]);
	const shownCount = $derived(shown.length);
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

	/** Moves a shortcut past its shown neighbour. */
	function move(id: ShortcutId, delta: -1 | 1) {
		const at = shown.indexOf(id);
		if (at < 0 || at + delta < 0 || at + delta >= shown.length) return;
		const before = delta < 0 ? shown[at - 1] : (shown[at + 2] ?? null);
		save((r) => ({ ...r, shortcuts: placeShortcut(r.shortcuts, id, before) }));
	}

	function drop(target: ShortcutId) {
		const id = dragId;
		dragId = null;
		if (!id || id === target) return;
		const from = shown.indexOf(id);
		const to = shown.indexOf(target);
		const before = from < to ? (shown[to + 1] ?? null) : target;
		save((r) => ({ ...r, shortcuts: placeShortcut(r.shortcuts, id, before) }));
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
		<h2 class="text-base font-semibold">{t('layout.rail')}</h2>
		<p class="text-sm text-muted-foreground">{t('layout.rail.body')}</p>
	</div>
	<ul class="flex flex-col divide-y rounded-md border" data-testid="rail-shortcuts">
		{#each rows as row, index (row.id)}
			{@const Icon = icons.get(row.id)}
			{@const label = labelOf(row.id)}
			<li
				class={cn(
					'flex items-center gap-2 px-2 py-1.5',
					dragId === row.id && 'opacity-50',
					!row.shown && 'text-muted-foreground'
				)}
				data-testid="shortcut-row"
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
						data-testid="shortcut-show-{row.id}"
						onchange={(event) => {
							// Read now: the change is applied again when it is saved, after the event.
							const checked = event.currentTarget.checked;
							save((r) => ({ ...r, shortcuts: setShortcutShown(r.shortcuts, row.id, checked) }));
						}}
					/>
					{#if Icon}<Icon class="size-4 shrink-0" />{/if}
					<span class="truncate">{label ? t(label) : row.id}</span>
				</label>
				{#if row.shown}
					<Button
						variant="ghost"
						size="icon"
						disabled={index === 0}
						aria-label={t('layout.moveUp')}
						title={t('layout.moveUp')}
						data-testid="shortcut-up-{row.id}"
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
						data-testid="shortcut-down-{row.id}"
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
			checked={rail.expanded}
			data-testid="rail-expanded"
			onchange={(event) => {
				const expanded = event.currentTarget.checked;
				save((r) => ({ ...r, expanded }));
			}}
		/>
		{t('layout.rail.expanded')}
	</label>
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
