<script lang="ts">
	import type { Snippet } from 'svelte';

	// A widget's heading and body, laid out like the overview's own sections (spec 17 §7).

	let {
		title,
		href,
		actions,
		children
	}: { title: string; href?: string; actions?: Snippet; children: Snippet } = $props();
	const headingId = $props.id();
</script>

<section aria-labelledby={headingId} class="flex min-w-0 flex-1 flex-col gap-3">
	<div class="flex min-h-8 items-center justify-between gap-2">
		<h2 id={headingId} class="truncate text-sm font-semibold">
			{#if href}<a {href} class="hover:underline">{title}</a>{:else}{title}{/if}
		</h2>
		{@render actions?.()}
	</div>
	{@render children()}
</section>
