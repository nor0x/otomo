<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props, renderNode }: ComponentRenderProps<PropsOf<'Tab'>> = $props();
</script>

<div class="flex flex-col gap-3" data-ou="Tab">{@render renderNode(props.children)}</div>
