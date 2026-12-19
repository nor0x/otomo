<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props }: ComponentRenderProps<PropsOf<'Badge'>> = $props();

	const tones = {
		info: 'border-sky-500/40 bg-sky-500/10',
		success: 'border-emerald-500/40 bg-emerald-500/10',
		warning: 'border-amber-500/40 bg-amber-500/10',
		danger: 'border-destructive/40 bg-destructive/10'
	};
</script>

<span
	class={[
		'inline-flex w-fit items-center rounded-full border px-2 py-0.5 text-xs font-medium',
		tones[props.tone ?? 'info']
	]}
	data-ou="Badge"
>
	{props.text}
</span>
