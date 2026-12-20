<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import { createStateField, getOpenUIContext } from '@openuidev/svelte-lang';
	import { useFieldRules, fieldId } from '../fields.svelte.ts';

	let { props }: ComponentRenderProps<PropsOf<'TextArea'>> = $props();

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

<div class="flex min-w-0 flex-col gap-1" data-ou="TextArea">
	<textarea
		{id}
		name={props.name}
		rows={4}
		placeholder={props.placeholder ?? undefined}
		disabled={ui.isStreaming}
		aria-invalid={!!error.current}
		aria-describedby={error.current ? `${id}-error` : undefined}
		class="flex min-h-20 w-full rounded-md border border-input bg-surface px-3 py-2 text-sm shadow-xs placeholder:text-muted-foreground disabled:cursor-not-allowed disabled:opacity-50 aria-invalid:border-destructive"
		value={(field.value as string | null | undefined) ?? ''}
		oninput={(event) => field.setValue(event.currentTarget.value)}
		onblur={() => error.check()}></textarea>
	{#if error.current}<p id="{id}-error" class="text-xs text-destructive">{error.current}</p>{/if}
</div>
