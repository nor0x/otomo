<script lang="ts">
	import AgentAvatar from './agent-avatar.svelte';

	// Test host: `count` avatars of `size` px, the first `staticFirst` of them forced static.
	let {
		count,
		size,
		staticFirst = 0
	}: { count: number; size: number; staticFirst?: number } = $props();
</script>

{#each { length: count }, i (i)}
	<AgentAvatar seed="seed-{i}" {size} mode={i < staticFirst ? 'static' : 'auto'} />
{/each}
