<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import { createStateField, getOpenUIContext } from '@openuidev/svelte-lang';
	import { fieldId } from '../fields.svelte.ts';

	let { props }: ComponentRenderProps<PropsOf<'Slider'>> = $props();

	const ui = getOpenUIContext();
	const id = fieldId();
	const field = createStateField(
		() => props.name,
		() => props.value
	);
</script>

<div class="flex min-w-0 items-center gap-3" data-ou="Slider">
	<input
		{id}
		type="range"
		name={props.name}
		min={props.min}
		max={props.max}
		step={props.step ?? 1}
		disabled={ui.isStreaming}
		class="w-full accent-primary"
		value={(field.value as number | null | undefined) ?? props.min}
		oninput={(event) => field.setValue(Number(event.currentTarget.value))}
	/>
	<output for={id} class="w-12 text-right text-sm tabular-nums">
		{(field.value as number | null | undefined) ?? props.min}
	</output>
</div>
