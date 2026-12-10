<script lang="ts">
	import type { Snippet } from 'svelte';

	let { title, actions }: { title: string; actions?: Snippet } = $props();
</script>

<svelte:head><title>{title} · otomo</title></svelte:head>

<header class="flex items-center justify-between gap-4 border-b px-4 py-3 sm:px-6 lg:pr-14">
	<h1 class="truncate text-lg font-semibold">{title}</h1>
	{@render actions?.()}
</header>
