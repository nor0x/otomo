<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import { asText } from '../format.ts';

	let { props }: ComponentRenderProps<PropsOf<'Stat'>> = $props();
</script>

<div class="min-w-0 rounded-lg border bg-surface px-3 py-2" data-ou="Stat" title={props.help}>
	<p class="text-xs text-muted-foreground">{props.label}</p>
	<p class="text-2xl font-semibold tabular-nums">{asText(props.value)}</p>
	{#if props.delta}
		<p
			class={[
				'text-xs',
				props.trend === 'up' && 'text-emerald-600 dark:text-emerald-400',
				props.trend === 'down' && 'text-destructive',
				(!props.trend || props.trend === 'flat') && 'text-muted-foreground'
			]}
		>
			{props.trend === 'up' ? '▲ ' : props.trend === 'down' ? '▼ ' : ''}{props.delta}
		</p>
	{/if}
</div>
