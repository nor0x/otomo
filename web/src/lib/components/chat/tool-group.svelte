<script lang="ts">
	import { ChevronRight, LoaderCircle } from '@lucide/svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import { groupLabel, type ToolCallView } from './chat-items.ts';
	import ToolCallCard from './tool-call-card.svelte';

	let { calls }: { calls: ToolCallView[] } = $props();

	let open = $state(false);
	const label = $derived(groupLabel(calls));
	const busy = $derived(calls.some((c) => c.status === 'Running' || c.status === 'Pending'));
	const failed = $derived(calls.filter((c) => c.status === 'Failed').length);
</script>

<div
	class="rounded-lg border bg-surface text-sm"
	data-testid="tool-group"
	data-count={calls.length}
>
	<button
		type="button"
		class="flex w-full items-center gap-2 rounded-lg px-3 py-2 text-left hover:bg-muted/50"
		aria-expanded={open}
		onclick={() => (open = !open)}
	>
		<ChevronRight
			class={cn(
				'size-3.5 shrink-0 text-muted-foreground transition-transform',
				open && 'rotate-90'
			)}
		/>
		<span class="flex-1 font-medium">{t(label.key, { count: label.count })}</span>
		{#if failed}
			<span class="text-xs text-destructive">{t('chat.tool.group.failed', { count: failed })}</span>
		{/if}
		{#if busy}
			<LoaderCircle class="size-4 animate-spin text-status-running motion-reduce:animate-none" />
		{/if}
	</button>
	{#if open}
		<div class="flex flex-col border-t py-1">
			{#each calls as call (call.id)}
				<ToolCallCard {call} nested />
			{/each}
		</div>
	{/if}
</div>
