<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props }: ComponentRenderProps<PropsOf<'List'>> = $props();
</script>

<svelte:element
	this={props.ordered ? 'ol' : 'ul'}
	class={['min-w-0 divide-y', props.ordered && 'list-inside list-decimal']}
	data-ou="List"
>
	{#each props.items as item, index (index)}
		<li class="flex items-start gap-3 py-1.5">
			<div class="min-w-0 flex-1">
				<p class="text-sm font-medium">{item.props.title}</p>
				{#if item.props.description}<p class="text-sm text-muted-foreground">
						{item.props.description}
					</p>{/if}
			</div>
			{#if item.props.trailing}<span class="shrink-0 text-sm text-muted-foreground">
					{item.props.trailing}
				</span>{/if}
		</li>
	{/each}
</svelte:element>
