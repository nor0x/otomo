<script lang="ts">
	import type { HTMLAttributes } from 'svelte/elements';
	import { cn } from '#lib/utils.ts';

	let { class: className, children, ...rest }: HTMLAttributes<HTMLElement> = $props();
</script>

<kbd
	class={cn(
		'inline-flex h-5 min-w-5 items-center justify-center rounded border bg-muted px-1 font-mono text-[11px] text-muted-foreground',
		className
	)}
	{...rest}
>
	{@render children?.()}
</kbd>
