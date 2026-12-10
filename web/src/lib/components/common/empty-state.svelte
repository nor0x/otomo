<script lang="ts">
	import type { Component, Snippet } from 'svelte';

	let {
		icon: Icon,
		title,
		body,
		children
	}: { icon?: Component; title: string; body?: string; children?: Snippet } = $props();
</script>

<div class="mx-auto flex max-w-md flex-col items-center gap-3 px-6 py-16 text-center">
	{#if Icon}
		<div class="rounded-full bg-accent p-3 text-accent-foreground"><Icon class="size-6" /></div>
	{/if}
	<h2 class="text-lg font-semibold">{title}</h2>
	{#if body}<p class="text-sm text-muted-foreground">{body}</p>{/if}
	{@render children?.()}
</div>
