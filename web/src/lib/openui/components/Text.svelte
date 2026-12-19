<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import Markdown from '#lib/components/markdown/markdown.svelte';

	let { props }: ComponentRenderProps<PropsOf<'Text'>> = $props();
</script>

<div
	class={[
		'min-w-0',
		props.variant === 'muted' && 'text-muted-foreground',
		props.variant === 'small' && 'text-xs text-muted-foreground'
	]}
	data-ou="Text"
>
	<Markdown source={props.markdown} />
</div>
