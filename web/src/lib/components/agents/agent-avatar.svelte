<script lang="ts">
	import type { Schemas } from '#lib/api/client.ts';
	import { cn } from '#lib/utils.ts';

	let {
		appearance,
		size = 'md',
		class: className
	}: {
		appearance: Schemas['AgentAppearance'];
		size?: 'sm' | 'md' | 'lg';
		class?: string;
	} = $props();
</script>

<span
	class={cn(
		'inline-flex shrink-0 items-center justify-center rounded-lg',
		size === 'sm' && 'size-7 text-base',
		size === 'md' && 'size-10 text-xl',
		size === 'lg' && 'size-14 text-3xl',
		className
	)}
	style:background-color="color-mix(in oklch, {appearance.color ?? '#6366f1'} 22%, transparent)"
	aria-hidden="true"
>
	{appearance.emoji ?? '🤖'}
</span>
