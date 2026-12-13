<script lang="ts">
	import { Brain, ChevronRight } from '@lucide/svelte';
	import type { AssistantMessagePayload, ThreadEntry } from '#lib/api/threads.ts';
	import Markdown from '#lib/components/markdown/markdown.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	let { entry, payload }: { entry: ThreadEntry; payload: AssistantMessagePayload } = $props();

	const streaming = $derived(entry.state === 'Streaming');
	const thinking = $derived(streaming && !payload.text);
	let reasoningOpen = $state(false);
</script>

<article
	class="flex flex-col gap-2"
	data-testid="assistant-message"
	data-seq={entry.seq}
	data-state={entry.state}
>
	{#if payload.reasoning}
		<div class="text-sm">
			<button
				type="button"
				class="inline-flex items-center gap-1.5 rounded-md py-0.5 text-muted-foreground hover:text-foreground"
				aria-expanded={reasoningOpen}
				onclick={() => (reasoningOpen = !reasoningOpen)}
				data-testid="reasoning-toggle"
			>
				<ChevronRight class={cn('size-3.5 transition-transform', reasoningOpen && 'rotate-90')} />
				<Brain class="size-3.5" />
				<span class={cn(thinking && 'animate-pulse motion-reduce:animate-none')}>
					{thinking ? t('chat.reasoning.thinking') : t('chat.reasoning.done')}
				</span>
			</button>
			{#if reasoningOpen}
				<div
					class="mt-1 border-l-2 pl-3 whitespace-pre-wrap text-muted-foreground"
					data-testid="reasoning"
				>
					{payload.reasoning}
				</div>
			{/if}
		</div>
	{/if}
	{#if payload.text}
		<Markdown source={payload.text} {streaming} />
	{:else if streaming && !payload.reasoning}
		<span class="inline-flex gap-1 py-2" role="status" aria-label={t('chat.reasoning.thinking')}>
			{#each [0, 150, 300] as delay (delay)}
				<span
					class="size-1.5 animate-bounce rounded-full bg-muted-foreground motion-reduce:animate-none"
					style:animation-delay="{delay}ms"
				></span>
			{/each}
		</span>
	{/if}
	{#if payload.state === 'Aborted'}
		<p class="text-xs text-muted-foreground" data-testid="aborted">{t('chat.message.aborted')}</p>
	{/if}
</article>
