<script lang="ts">
	import { onDestroy } from 'svelte';
	import HomeDashboard from '#lib/components/home/home-dashboard.svelte';
	import { getRoomData } from '#lib/home/room-data.svelte.ts';
	import { layout } from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	// The `board` block (spec 26 §5.4): the spec 20 widget board of the `layout` preference, shown while the room's
	// "Board" option is on. Its widgets stay in `layout.home.widgets`, so `update_layout` keeps working on it.

	// The board takes no options; the props are declared so that it fits the block registry.
	// eslint-disable-next-line @typescript-eslint/no-unused-vars
	let { options, type }: { options?: Record<string, unknown>; type?: string } = $props();

	const data = getRoomData();
	let board = $state<{ edit: () => void }>();

	$effect(() => {
		data.board = board;
	});
	onDestroy(() => {
		if (data.board === board) data.board = undefined;
	});
</script>

{#if layout.room.board}
	<section class="mx-auto flex w-full max-w-6xl flex-col gap-2" aria-labelledby="board-heading">
		<h2
			id="board-heading"
			class="text-xs font-semibold tracking-wide text-muted-foreground uppercase"
		>
			{t('room.board')}
		</h2>
		<HomeDashboard
			bind:this={board}
			agents={data.agents}
			runs={data.runs}
			status={data.status.data}
		/>
	</section>
{/if}
