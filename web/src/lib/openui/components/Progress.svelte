<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props }: ComponentRenderProps<PropsOf<'Progress'>> = $props();

	const max = $derived(props.max && props.max > 0 ? props.max : 100);
	const value = $derived(
		Math.min(max, Math.max(0, Number.isFinite(props.value) ? props.value : 0))
	);
</script>

<div class="min-w-0" data-ou="Progress">
	{#if props.label}<p class="mb-1 text-xs text-muted-foreground">{props.label}</p>{/if}
	<div
		role="progressbar"
		aria-label={props.label ?? undefined}
		aria-valuemin={0}
		aria-valuemax={max}
		aria-valuenow={value}
		class="h-2 overflow-hidden rounded-full bg-muted"
	>
		<div class="h-full rounded-full bg-primary" style:width="{(value / max) * 100}%"></div>
	</div>
</div>
