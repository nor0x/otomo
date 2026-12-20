<script lang="ts" module>
	import type { Component } from 'svelte';

	export interface MenuItem {
		label: string;
		/** Tells items apart when labels can repeat (names people choose); else the label. */
		key?: string;
		icon?: Component;
		onselect: () => void;
		destructive?: boolean;
		disabled?: boolean;
	}
</script>

<script lang="ts">
	import { DropdownMenu } from 'bits-ui';
	import type { Snippet } from 'svelte';
	import { cn } from '#lib/utils.ts';

	/**
	 * A dropdown menu of actions; `trigger` renders the button with the props bits-ui gives it. A menu taller than the
	 * room below (or above) its trigger scrolls, so long lists (every agent of a big workspace) stay reachable.
	 */
	let {
		items,
		align = 'end',
		side = 'bottom',
		trigger
	}: {
		items: MenuItem[];
		align?: 'start' | 'center' | 'end';
		side?: 'top' | 'bottom';
		trigger: Snippet<[{ props: Record<string, unknown> }]>;
	} = $props();
</script>

<DropdownMenu.Root>
	<DropdownMenu.Trigger>
		{#snippet child({ props })}
			{@render trigger({ props })}
		{/snippet}
	</DropdownMenu.Trigger>
	<DropdownMenu.Portal>
		<DropdownMenu.Content
			{align}
			{side}
			sideOffset={4}
			class="z-50 max-h-(--bits-dropdown-menu-content-available-height) min-w-44 overflow-y-auto rounded-lg border bg-surface p-1 text-sm shadow-lg"
		>
			{#each items as item (item.key ?? item.label)}
				<DropdownMenu.Item
					disabled={item.disabled}
					onSelect={item.onselect}
					class={cn(
						'flex cursor-default items-center gap-2 rounded-md px-2 py-1.5 outline-none select-none data-disabled:opacity-50 data-highlighted:bg-muted [&_svg]:size-4',
						item.destructive && 'text-destructive'
					)}
				>
					{#if item.icon}<item.icon />{/if}
					{item.label}
				</DropdownMenu.Item>
			{/each}
		</DropdownMenu.Content>
	</DropdownMenu.Portal>
</DropdownMenu.Root>
