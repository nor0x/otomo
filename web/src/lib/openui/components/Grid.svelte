<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props, renderNode }: ComponentRenderProps<PropsOf<'Grid'>> = $props();

	const columns = $derived(
		['', '', 'sm:grid-cols-2', 'sm:grid-cols-2 lg:grid-cols-3', 'sm:grid-cols-2 lg:grid-cols-4'][
			Math.min(4, Math.max(1, Math.round(props.columns ?? 2)))
		]
	);
</script>

<div class={['grid min-w-0 grid-cols-1 gap-3', columns]} data-ou="Grid">
	{@render renderNode(props.children)}
</div>
