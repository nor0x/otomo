<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props, renderNode }: ComponentRenderProps<PropsOf<'Accordion'>> = $props();
</script>

<div class="min-w-0 divide-y rounded-lg border" data-ou="Accordion">
	{#each props.items as item, index (index)}
		<details class="group px-3" open={item.props.open ?? false}>
			<summary class="cursor-pointer py-2 text-sm font-medium">{item.props.title}</summary>
			<div class="flex flex-col gap-3 pb-3">{@render renderNode(item.props.children)}</div>
		</details>
	{/each}
</div>
