<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props, renderNode }: ComponentRenderProps<PropsOf<'Buttons'>> = $props();
</script>

<div class="flex flex-wrap gap-2" data-ou="Buttons">{@render renderNode(props.children)}</div>
