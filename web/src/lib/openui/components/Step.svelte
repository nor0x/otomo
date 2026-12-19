<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props }: ComponentRenderProps<PropsOf<'Step'>> = $props();

	const icons = { pending: '○', active: '◐', done: '●', error: '✕' };
</script>

<div class="flex gap-2 text-sm" data-ou="Step">
	<span aria-hidden="true">{icons[props.status ?? 'pending']}</span>
	<div>
		<p class="font-medium">{props.title}</p>
		{#if props.description}<p class="text-muted-foreground">{props.description}</p>{/if}
	</div>
</div>
