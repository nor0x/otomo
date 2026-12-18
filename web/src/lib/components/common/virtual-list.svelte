<script lang="ts" generics="T">
	import type { Snippet } from 'svelte';
	import type { Attachment } from 'svelte/attachments';
	import { cn } from '#lib/utils.ts';
	import { firstVisible } from './virtual.ts';

	// A virtualized list (spec 18 §7: the logs table): only the rows in view (plus a margin) are rendered. Rows may have
	// any height and change it (an expanded row); heights are measured as rows render and estimated until then.

	let {
		items,
		key,
		estimate = 36,
		overscan = 400,
		row,
		onend,
		class: className,
		...rest
	}: {
		items: readonly T[];
		key: (item: T) => string | number;
		/** Height of a row not measured yet. */
		estimate?: number;
		/** Pixels rendered above and below the viewport. */
		overscan?: number;
		row: Snippet<[T, number]>;
		/** Called when the last row comes into view (load the next page). */
		onend?: () => void;
		class?: string;
		[attr: `data-${string}`]: unknown;
		role?: string;
		'aria-label'?: string;
	} = $props();

	let viewport = $state<HTMLDivElement>();
	let scrollTop = $state(0);
	let viewportHeight = $state(0);
	let heights = $state<Record<string, number>>({});

	const offsets = $derived.by(() => {
		const result = new Array<number>(items.length + 1);
		result[0] = 0;
		for (let i = 0; i < items.length; i++) {
			result[i + 1] = result[i] + (heights[String(key(items[i]))] ?? estimate);
		}
		return result;
	});
	const total = $derived(offsets[items.length]);
	const start = $derived(
		items.length ? firstVisible(offsets, Math.max(0, scrollTop - overscan)) : 0
	);
	const end = $derived.by(() => {
		const bottom = scrollTop + viewportHeight + overscan;
		let i = start;
		while (i < items.length && offsets[i] < bottom) i++;
		return i;
	});
	const visible = $derived(items.slice(start, end));

	$effect(() => {
		if (onend && items.length && end >= items.length && viewportHeight > 0) onend();
	});

	let observer: ResizeObserver | undefined;
	function measure(rowKey: string): Attachment<HTMLElement> {
		return (element) => {
			observer ??= new ResizeObserver((entries) => {
				for (const entry of entries) {
					const k = (entry.target as HTMLElement).dataset.virtualKey;
					const h = Math.round(
						entry.borderBoxSize?.[0]?.blockSize ?? entry.target.getBoundingClientRect().height
					);
					if (k !== undefined && h > 0 && heights[k] !== h) heights[k] = h;
				}
			});
			element.dataset.virtualKey = rowKey;
			observer.observe(element);
			return () => observer?.unobserve(element);
		};
	}

	$effect(() => () => observer?.disconnect());
</script>

<div
	bind:this={viewport}
	bind:clientHeight={viewportHeight}
	class={cn('relative min-h-0 overflow-auto', className)}
	onscroll={() => (scrollTop = viewport?.scrollTop ?? 0)}
	{...rest}
>
	<div style:height="{total}px" style:padding-top="{offsets[start] ?? 0}px" class="box-border">
		{#each visible as item, i (key(item))}
			<div {@attach measure(String(key(item)))}>
				{@render row(item, start + i)}
			</div>
		{/each}
	</div>
</div>
