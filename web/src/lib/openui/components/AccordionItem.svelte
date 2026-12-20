<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props, renderNode }: ComponentRenderProps<PropsOf<'AccordionItem'>> = $props();
</script>

<details class="rounded-lg border px-3" open={props.open ?? false} data-ou="AccordionItem">
	<summary class="cursor-pointer py-2 text-sm font-medium">{props.title}</summary>
	<div class="flex flex-col gap-3 pb-3">{@render renderNode(props.children)}</div>
</details>
