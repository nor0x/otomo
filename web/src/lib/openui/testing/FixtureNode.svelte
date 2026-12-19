<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';

	// Any component of the fixtures' test library: renders every prop, so nested elements mount.
	let { props, renderNode }: ComponentRenderProps = $props();
</script>

<div>
	{#each Object.values(props) as value, index (index)}
		{#if value !== null && typeof value === 'object'}{@render renderNode(value)}{/if}
	{/each}
</div>
