<script lang="ts">
	import type { HTMLAttributes } from 'svelte/elements';
	import { cn } from '#lib/utils.ts';

	let { class: className, children, ...rest }: HTMLAttributes<HTMLSpanElement> = $props();
</script>

<span
	class={cn(
		'inline-flex min-w-5 items-center justify-center rounded-full bg-primary px-1.5 text-xs font-medium text-primary-foreground',
		className
	)}
	{...rest}
>
	{@render children?.()}
</span>
