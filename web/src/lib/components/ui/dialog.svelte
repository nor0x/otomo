<script lang="ts">
	import { Dialog } from 'bits-ui';
	import type { Snippet } from 'svelte';
	import { cn } from '#lib/utils.ts';

	/** A modal dialog; `side` turns it into a sheet sliding in from that edge. */
	let {
		open = $bindable(false),
		title,
		description,
		side,
		class: className,
		children
	}: {
		open?: boolean;
		title: string;
		description?: string;
		side?: 'left' | 'right' | 'bottom';
		class?: string;
		children: Snippet;
	} = $props();

	const position = $derived(
		side === 'left'
			? 'inset-y-0 left-0 h-full w-72 max-w-[85vw] border-r'
			: side === 'right'
				? 'inset-y-0 right-0 h-full w-96 max-w-[90vw] border-l'
				: side === 'bottom'
					? 'inset-x-0 bottom-0 max-h-[90vh] rounded-t-xl border-t pb-[env(safe-area-inset-bottom)]'
					: 'top-[15vh] left-1/2 w-[calc(100%-2rem)] max-w-lg -translate-x-1/2 rounded-xl border'
	);
</script>

<Dialog.Root bind:open>
	<Dialog.Portal>
		<Dialog.Overlay class="fixed inset-0 z-50 bg-black/40" />
		<Dialog.Content class={cn('fixed z-50 bg-surface shadow-lg', position, className)}>
			<Dialog.Title class="sr-only">{title}</Dialog.Title>
			{#if description}
				<Dialog.Description class="sr-only">{description}</Dialog.Description>
			{/if}
			{@render children()}
		</Dialog.Content>
	</Dialog.Portal>
</Dialog.Root>
