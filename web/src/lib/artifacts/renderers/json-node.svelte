<script lang="ts">
	import { untrack } from 'svelte';
	import { ChevronRight } from '@lucide/svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import Self from './json-node.svelte';

	// One value of a JSON tree. Objects and arrays fold; the first two levels start open. Values are text, never HTML.

	let {
		name,
		value,
		depth = 0
	}: { name: string | null; value: unknown; depth?: number } = $props();

	const isArray = $derived(Array.isArray(value));
	const isObject = $derived(value !== null && typeof value === 'object');
	const entries = $derived(
		isObject ? Object.entries(value as Record<string, unknown>) : ([] as [string, unknown][])
	);
	let open = $state(untrack(() => depth < 2));

	function scalar(v: unknown): string {
		return typeof v === 'string' ? JSON.stringify(v) : String(v);
	}
</script>

<div class="font-mono text-xs leading-5" style:padding-left={depth ? '1rem' : undefined}>
	{#if isObject}
		<button
			type="button"
			class="inline-flex items-center gap-1 rounded hover:bg-muted"
			aria-expanded={open}
			onclick={() => (open = !open)}
		>
			<ChevronRight class={cn('size-3 transition-transform', open && 'rotate-90')} />
			{#if name !== null}<span class="text-primary">{name}</span>:{/if}
			<span class="text-muted-foreground">
				{isArray
					? t('artifacts.json.items', { count: entries.length })
					: t('artifacts.json.keys', { count: entries.length })}
			</span>
		</button>
		{#if open}
			{#each entries as [key, child] (key)}
				<Self name={isArray ? `[${key}]` : key} value={child} depth={depth + 1} />
			{/each}
		{/if}
	{:else}
		<span class="pl-4">
			{#if name !== null}<span class="text-primary">{name}</span>:{/if}
			<span
				class={cn(
					'break-all',
					typeof value === 'string' && 'text-status-running',
					typeof value === 'number' && 'text-status-waiting',
					(value === null || typeof value === 'boolean') && 'text-muted-foreground'
				)}
			>
				{scalar(value)}
			</span>
		</span>
	{/if}
</div>
