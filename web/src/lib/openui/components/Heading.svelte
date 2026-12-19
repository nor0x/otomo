<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props }: ComponentRenderProps<PropsOf<'Heading'>> = $props();

	const level = $derived(Math.min(4, Math.max(1, Math.round(props.level ?? 2))));
	const sizes = ['text-xl', 'text-lg', 'text-base', 'text-sm'];
</script>

<div
	role="heading"
	aria-level={level + 1}
	class={['font-semibold', sizes[level - 1]]}
	data-ou="Heading"
>
	{props.text}
</div>
