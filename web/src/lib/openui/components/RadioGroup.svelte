<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import { createStateField, getOpenUIContext } from '@openuidev/svelte-lang';
	import { useFieldRules, fieldId } from '../fields.svelte.ts';

	let { props }: ComponentRenderProps<PropsOf<'RadioGroup'>> = $props();

	const ui = getOpenUIContext();
	const id = fieldId();
	const field = createStateField(
		() => props.name,
		() => props.value
	);
	const error = useFieldRules(
		() => props.name,
		() => props.rules,
		() => field.value
	);
</script>

<div
	role="radiogroup"
	class="flex min-w-0 flex-col gap-1"
	data-ou="RadioGroup"
	{id}
	aria-labelledby="{id}-label"
	aria-invalid={!!error.current}
>
	{#each props.items as item, index (index)}
		<label class="inline-flex items-center gap-2 text-sm">
			<input
				type="radio"
				name="{id}-{props.name}"
				value={item.props.value}
				checked={field.value === item.props.value}
				disabled={ui.isStreaming}
				onchange={() => {
					field.setValue(item.props.value);
					error.check();
				}}
			/>
			{item.props.label}
		</label>
	{/each}
	{#if error.current}<p class="text-xs text-destructive">{error.current}</p>{/if}
</div>
