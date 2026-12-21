<script lang="ts">
	import Menu from './menu.svelte';

	// Test host: a menu of `count` items; `onselect` gets the chosen item's number.
	let { count, onselect }: { count: number; onselect: (index: number) => void } = $props();
</script>

<Menu
	align="start"
	items={Array.from({ length: count }, (_, i) => ({
		key: String(i),
		label: `Agent ${i + 1}`,
		onselect: () => onselect(i + 1)
	}))}
>
	{#snippet trigger({ props })}
		<button {...props} type="button">Choose</button>
	{/snippet}
</Menu>
