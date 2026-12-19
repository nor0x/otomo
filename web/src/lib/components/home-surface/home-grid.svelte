<script lang="ts">
	import type { Snippet } from 'svelte';
	import {
		gridPlacement,
		stackMinHeight,
		stackOrder,
		type GridBlock,
		type GridLayout
	} from '#lib/home/design.ts';
	import HomeBlock from './home-block.svelte';

	// A grid design (spec 26 §6.1): a 12-column CSS grid with the design's row height and gap, each block in its cell.
	// Rows are at least `rowHeight` tall and grow for `auto` blocks. On phones (`phone: "stack"`) the blocks stack in
	// row, column order with their natural heights, at least half their grid height.

	// The editor draws its handles over each block through `edit` (spec 26 §6.4).
	let { layout, phone, edit }: { layout: GridLayout; phone: boolean; edit?: Snippet<[GridBlock]> } =
		$props();
</script>

{#if phone}
	<div
		class="home-grid flex flex-col"
		style:gap="{layout.gap}px"
		data-testid="home-grid"
		data-phone
	>
		{#each stackOrder(layout.blocks) as block (block.id)}
			<div style:min-height="{stackMinHeight(block, layout)}px" class="flex flex-col">
				<HomeBlock {block} />
			</div>
		{/each}
	</div>
{:else}
	<div
		class="home-grid grid"
		style:grid-template-columns="repeat({layout.columns}, minmax(0, 1fr))"
		style:grid-auto-rows="minmax({layout.rowHeight}px, auto)"
		style:gap="{layout.gap}px"
		data-testid="home-grid"
	>
		{#each layout.blocks as block (block.id)}
			<div
				style={gridPlacement(block, layout)}
				class="flex min-h-0 min-w-0 flex-col"
				class:relative={edit}
			>
				<HomeBlock {block} fixed={block.h !== 'auto'} />
				{@render edit?.(block)}
			</div>
		{/each}
	</div>
{/if}
