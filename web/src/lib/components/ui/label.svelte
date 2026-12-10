<script lang="ts">
	import type { HTMLLabelAttributes } from 'svelte/elements';
	import { cn } from '#lib/utils.ts';

	let { class: className, children, ...rest }: HTMLLabelAttributes = $props();
</script>

<label class={cn('text-sm leading-none font-medium', className)} {...rest}>
	{@render children?.()}
</label>
