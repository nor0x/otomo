<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import { createStateField, getOpenUIContext } from '@openuidev/svelte-lang';
	import { fieldId } from '../fields.svelte.ts';

	let { props }: ComponentRenderProps<PropsOf<'CheckBox'>> = $props();

	const ui = getOpenUIContext();
	const id = fieldId();
	const field = createStateField(
		() => props.name,
		() => props.value
	);
</script>

<label class="inline-flex items-center gap-2 text-sm" data-ou="CheckBox">
	<input
		{id}
		type="checkbox"
		name={props.name}
		class="peer size-4 accent-primary"
		checked={field.value === true}
		disabled={ui.isStreaming}
		onchange={(event) => field.setValue(event.currentTarget.checked)}
	/>
	{props.label}
</label>
