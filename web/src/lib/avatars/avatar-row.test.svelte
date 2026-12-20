<script lang="ts">
	import AgentAvatar from './agent-avatar.svelte';

	// Test host: `count` avatars of `size` px, the first `staticFirst` of them forced static; with `yieldsLive`, like the
	// rail's, and then `page` avatars of the page after them.
	let {
		count,
		size,
		staticFirst = 0,
		yieldsLive = false,
		page = 0
	}: {
		count: number;
		size: number;
		staticFirst?: number;
		yieldsLive?: boolean;
		page?: number;
	} = $props();
</script>

{#each { length: count }, i (i)}
	<AgentAvatar seed="seed-{i}" {size} mode={i < staticFirst ? 'static' : 'auto'} {yieldsLive} />
{/each}
<div data-testid="page">
	{#each { length: page }, i (i)}
		<AgentAvatar seed="page-{i}" {size} />
	{/each}
</div>
