<script lang="ts" module>
	export interface TabStripItem {
		id: string;
		label: string;
		/** Shown on hover, e.g. a tab's URL. */
		title?: string;
		/** The close button's accessible name; without it the item has no close button. */
		closeLabel?: string;
		disabled?: boolean;
		closeDisabled?: boolean;
	}
</script>

<script lang="ts">
	import type { Snippet } from 'svelte';
	import { X } from '@lucide/svelte';
	import { cn } from '#lib/utils.ts';

	/**
	 * A row of closable items with one active, such as terminal sessions or browser tabs (spec 19 UI-14). It is a
	 * group of toggle buttons (`aria-pressed`) rather than an ARIA tablist: a tablist may hold only tabs, so close
	 * buttons inside one are invalid, and these strips switch what one view shows rather than separate panels.
	 * Close buttons are 24 px targets (WCAG 2.2 target size).
	 */
	let {
		label,
		items,
		active,
		onselect,
		onclose,
		trailing,
		itemClass,
		class: className
	}: {
		label: string;
		items: TabStripItem[];
		active: string | null;
		onselect: (id: string) => void;
		onclose?: (id: string) => void;
		/** After the items, e.g. a "new" button. */
		trailing?: Snippet;
		itemClass?: string;
		class?: string;
	} = $props();
</script>

<div
	role="group"
	aria-label={label}
	class={cn('flex items-center gap-1 overflow-x-auto', className)}
>
	{#each items as item (item.id)}
		<div
			class={cn(
				'flex min-w-0 items-center rounded-md border text-xs',
				active === item.id ? 'bg-accent text-accent-foreground' : 'bg-surface hover:bg-muted',
				itemClass
			)}
			data-testid="tab-strip-item"
		>
			<button
				type="button"
				aria-pressed={active === item.id}
				class="min-w-0 truncate px-2 py-1 text-left"
				title={item.title}
				disabled={item.disabled}
				onclick={() => onselect(item.id)}
			>
				{item.label}
			</button>
			{#if item.closeLabel && onclose}
				<button
					type="button"
					class="inline-flex size-6 shrink-0 items-center justify-center rounded text-muted-foreground hover:bg-muted hover:text-foreground"
					aria-label={item.closeLabel}
					disabled={item.closeDisabled}
					onclick={() => onclose(item.id)}
				>
					<X class="size-3" />
				</button>
			{/if}
		</div>
	{/each}
	{@render trailing?.()}
</div>
