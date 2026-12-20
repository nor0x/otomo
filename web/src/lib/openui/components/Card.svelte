<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props, renderNode }: ComponentRenderProps<PropsOf<'Card'>> = $props();
</script>

<section
	class="min-w-0 rounded-xl border bg-surface p-4 text-surface-foreground shadow-sm"
	data-ou="Card"
>
	{#if props.title}
		<h3 class="text-sm font-semibold">{props.title}</h3>
	{/if}
	{#if props.description}
		<p class="mt-0.5 text-sm text-muted-foreground">{props.description}</p>
	{/if}
	<div class={['flex min-w-0 flex-col gap-3', (props.title || props.description) && 'mt-3']}>
		{@render renderNode(props.children)}
	</div>
</section>
