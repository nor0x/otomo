<script lang="ts">
	import type { HTMLInputAttributes } from 'svelte/elements';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';

	let {
		id,
		label,
		hint,
		errors = [],
		value = $bindable(),
		...rest
	}: Omit<HTMLInputAttributes, 'value'> & {
		id: string;
		label: string;
		hint?: string;
		errors?: string[];
		value?: string | number | null;
	} = $props();
</script>

<div class="flex flex-col gap-1.5">
	<Label for={id}>{label}</Label>
	<Input
		{id}
		bind:value
		aria-invalid={errors.length > 0 || undefined}
		aria-describedby={errors.length || hint ? `${id}-help` : undefined}
		{...rest}
	/>
	{#if errors.length}
		<p id="{id}-help" class="text-xs text-destructive">{errors.join(' ')}</p>
	{:else if hint}
		<p id="{id}-help" class="text-xs text-muted-foreground">{hint}</p>
	{/if}
</div>
