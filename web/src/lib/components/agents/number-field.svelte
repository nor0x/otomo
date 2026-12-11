<script lang="ts" generics="T extends number | null">
	import { untrack } from 'svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';

	/**
	 * A number input bound to `number | null`. Empty means null when `nullable`; otherwise the last valid value is
	 * kept and the field shows that it is required.
	 */
	let {
		id,
		label,
		hint,
		value = $bindable(),
		nullable = false,
		min,
		max,
		step = 1,
		errors = []
	}: {
		id: string;
		label: string;
		hint?: string;
		value: T;
		nullable?: boolean;
		min?: number;
		max?: number;
		step?: number | 'any';
		errors?: string[];
	} = $props();

	let text = $state('');
	let invalid = $state(false);

	// Follow outside changes (load, reset, restore); typing that already matches the value is left alone.
	$effect(() => {
		const current = value;
		untrack(() => {
			const matches =
				text.trim() === '' ? current === null || current === undefined : Number(text) === current;
			if (!matches) {
				text = current === null || current === undefined ? '' : String(current);
				invalid = false;
			}
		});
	});

	function oninput(event: Event) {
		text = (event.currentTarget as HTMLInputElement).value;
		if (text.trim() === '') {
			invalid = !nullable;
			if (nullable) value = null as T;
			return;
		}
		const parsed = Number(text);
		invalid = !Number.isFinite(parsed);
		if (!invalid) value = parsed as T; // eslint-disable-line @typescript-eslint/no-unnecessary-type-assertion -- T is number or null; svelte-check needs it
	}

	const messages = $derived(invalid ? ['Enter a number.', ...errors] : errors);
</script>

<div class="flex flex-col gap-1.5">
	<Label for={id}>{label}</Label>
	<Input
		{id}
		type="number"
		inputmode="decimal"
		value={text}
		{oninput}
		{min}
		{max}
		{step}
		aria-invalid={messages.length > 0 || undefined}
		aria-describedby={messages.length || hint ? `${id}-help` : undefined}
	/>
	{#if messages.length}
		<p id="{id}-help" class="text-xs text-destructive">{messages.join(' ')}</p>
	{:else if hint}
		<p id="{id}-help" class="text-xs text-muted-foreground">{hint}</p>
	{/if}
</div>
