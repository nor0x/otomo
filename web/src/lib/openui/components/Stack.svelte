<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props, renderNode }: ComponentRenderProps<PropsOf<'Stack'>> = $props();

	const gap = $derived({ sm: 'gap-2', md: 'gap-3', lg: 'gap-5' }[props.gap ?? 'md']);
</script>

<div
	class={[
		'flex min-w-0',
		props.direction === 'row'
			? 'flex-row flex-wrap items-start [&>*]:min-w-48 [&>*]:flex-1'
			: 'flex-col',
		gap
	]}
	data-ou="Stack"
>
	{@render renderNode(props.children)}
</div>
