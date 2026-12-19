<script lang="ts">
	import { LayoutGrid, Plus } from '@lucide/svelte';
	import Room from '#lib/components/room/room.svelte';
	import { partOfDay } from '#lib/components/room/room.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { getRoomData } from '#lib/home/room-data.svelte.ts';
	import { session } from '#lib/state/session.svelte.ts';
	import { layout } from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	// The `room` block (spec 26 §5.4): the greeting, Arrange, and the spec 23 room. Options: `composer` (default on)
	// and `groups` (which of the room's groups to show).

	let { options = {} }: { options?: Record<string, unknown> } = $props();

	const data = getRoomData();
	const greeting = $derived(
		t(`room.greeting.${partOfDay(new Date().getHours())}`, {
			name: session.me?.displayName ?? ''
		})
	);
</script>

<div class="mx-auto flex w-full max-w-6xl flex-col gap-8">
	<header class="flex flex-wrap items-center justify-between gap-3">
		<h1 class="text-xl font-semibold" data-testid="greeting">{greeting}</h1>
		<div class="flex items-center gap-2">
			<Button
				variant="ghost"
				size="sm"
				aria-pressed={data.arranging}
				data-testid="room-arrange"
				onclick={() => data.toggleArrange()}
			>
				<LayoutGrid />{t('room.arrange')}
			</Button>
			<Button href="/agents/new" variant="outline" size="sm"><Plus />{t('rail.newAgent')}</Button>
		</div>
	</header>

	{#if data.arranging}
		<div
			class="flex flex-wrap gap-x-6 gap-y-2 rounded-lg border bg-surface p-3 text-sm"
			data-testid="room-options"
		>
			<label class="flex items-center gap-2">
				<input
					type="checkbox"
					checked={layout.room.showResting}
					onchange={(event) => {
						const showResting = event.currentTarget.checked;
						void layout.changeRoom((room) => ({ ...room, showResting })).catch(() => {});
					}}
				/>
				{t('layout.room.showResting')}
			</label>
			<label class="flex items-center gap-2">
				<input
					type="checkbox"
					checked={layout.room.board}
					onchange={(event) => {
						const shown = event.currentTarget.checked;
						void layout.changeRoom((room) => ({ ...room, board: shown })).catch(() => {});
					}}
				/>
				{t('layout.room.board')}
			</label>
		</div>
	{/if}

	<Room
		agents={data.roomAgents}
		runs={data.runs}
		requests={data.requests}
		loading={data.status.isPending}
		composer={options.composer !== false}
		shown={Array.isArray(options.groups) ? options.groups : null}
	/>
</div>
