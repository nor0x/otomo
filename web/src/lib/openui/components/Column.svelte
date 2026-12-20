<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props }: ComponentRenderProps<PropsOf<'Column'>> = $props();
</script>

<span class="text-xs text-muted-foreground" data-ou="Column">{props.label}</span>
