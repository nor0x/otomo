<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import { provideFieldId } from '../fields.svelte.ts';

	let { props, renderNode }: ComponentRenderProps<PropsOf<'FormControl'>> = $props();

	const id = provideFieldId();
</script>

<div class="flex min-w-0 flex-col gap-1" data-ou="FormControl">
	<label for={id} id="{id}-label" class="text-sm font-medium">{props.label}</label>
	{@render renderNode(props.field)}
	{#if props.hint}<p id="{id}-hint" class="text-xs text-muted-foreground">{props.hint}</p>{/if}
</div>
