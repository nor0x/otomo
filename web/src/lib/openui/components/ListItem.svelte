<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props }: ComponentRenderProps<PropsOf<'ListItem'>> = $props();
</script>

<div class="flex items-start gap-3 py-1.5" data-ou="ListItem">
	<div class="min-w-0 flex-1">
		<p class="text-sm font-medium">{props.title}</p>
		{#if props.description}<p class="text-sm text-muted-foreground">{props.description}</p>{/if}
	</div>
	{#if props.trailing}<span class="shrink-0 text-sm text-muted-foreground">
			{props.trailing}
		</span>{/if}
</div>
