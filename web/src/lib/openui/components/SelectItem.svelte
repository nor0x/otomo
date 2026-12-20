<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';

	let { props }: ComponentRenderProps<PropsOf<'SelectItem'>> = $props();
</script>

<span class="text-sm" data-ou="SelectItem">{props.label}</span>
