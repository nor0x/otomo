<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import { createStateField, getOpenUIContext } from '@openuidev/svelte-lang';
	import { useFieldRules, fieldId } from '../fields.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	let { props }: ComponentRenderProps<PropsOf<'Select'>> = $props();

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

<div class="flex min-w-0 flex-col gap-1" data-ou="Select">
	<select
		{id}
		name={props.name}
		disabled={ui.isStreaming}
		aria-invalid={!!error.current}
		aria-describedby={error.current ? `${id}-error` : undefined}
		class="flex h-9 w-full rounded-md border border-input bg-surface px-3 py-1 text-sm shadow-xs placeholder:text-muted-foreground disabled:cursor-not-allowed disabled:opacity-50 aria-invalid:border-destructive"
		value={(field.value as string | null | undefined) ?? ''}
		onchange={(event) => {
			field.setValue(event.currentTarget.value);
			error.check();
		}}
	>
		<option value="" disabled>{props.placeholder ?? t('openui.select')}</option>
		{#each props.items as item, index (index)}
			<option value={item.props.value}>{item.props.label}</option>
		{/each}
	</select>
	{#if error.current}<p id="{id}-error" class="text-xs text-destructive">{error.current}</p>{/if}
</div>
