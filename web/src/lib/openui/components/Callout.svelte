<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props }: ComponentRenderProps<PropsOf<'Callout'>> = $props();

	const tones = {
		info: 'border-sky-500/40 bg-sky-500/10',
		success: 'border-emerald-500/40 bg-emerald-500/10',
		warning: 'border-amber-500/40 bg-amber-500/10',
		danger: 'border-destructive/40 bg-destructive/10'
	};
</script>

<div
	role="note"
	class={['rounded-lg border px-3 py-2 text-sm', tones[props.tone ?? 'info']]}
	data-ou="Callout"
>
	{#if props.title}<p class="font-medium">{props.title}</p>{/if}
	<p class="whitespace-pre-line">{props.text}</p>
</div>
