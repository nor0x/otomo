<script lang="ts">
	import type { HTMLAttributes } from 'svelte/elements';
	import { cn } from '#lib/utils.ts';

	let { class: className, children, ...rest }: HTMLAttributes<HTMLDivElement> = $props();
</script>

<div
	class={cn('rounded-xl border bg-surface text-surface-foreground shadow-sm', className)}
	{...rest}
>
	{@render children?.()}
</div>
