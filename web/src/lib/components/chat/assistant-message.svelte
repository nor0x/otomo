<script lang="ts">
	import { Brain, ChevronRight } from '@lucide/svelte';
	import type { AssistantMessagePayload, ThreadEntry } from '#lib/api/threads.ts';
	import Markdown from '#lib/components/markdown/markdown.svelte';
	import type { OpenUiAction } from '#lib/openui/actions.ts';
	import { getChatActions } from '#lib/openui/chat-actions.ts';
	import { messageStateKey } from '#lib/openui/state.ts';
	import { preferences } from '#lib/state/preferences.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import { citationSource, type KnowledgeCitation } from './chat-items.ts';
	import { linkCitations } from './citations.ts';

	let {
		entry,
		payload,
		citations = []
	}: {
		entry: ThreadEntry;
		payload: AssistantMessagePayload;
		citations?: KnowledgeCitation[];
	} = $props();

	const streaming = $derived(entry.state === 'Streaming');
	// openui blocks render as UIs (spec 27 §6.1); their actions go to the chat view's host (§6.3).
	const actions = getChatActions();
	const openui = $derived({
		aborted: payload.state === 'Aborted',
		stateKey: (index: number) => messageStateKey(entry.id, index),
		onaction: actions
			? (index: number, action: OpenUiAction) => void actions.run(entry.seq, index, action)
			: undefined,
		// Only finished answers can be saved: the server reads the stored entry.
		onsave:
			actions?.canSave && !streaming ? (index: number) => actions.save(entry.seq, index) : undefined
	});
	const thinking = $derived(streaming && !payload.text);
	// The chat preference (spec 20) decides how reasoning starts: collapsed, expanded or not shown.
	let toggled = $state<boolean | null>(null);
	const reasoningOpen = $derived(toggled ?? preferences.chat.showReasoning === 'expanded');
	const showReasoning = $derived(preferences.chat.showReasoning !== 'hidden');

	// `[n]` citations of knowledge_search hits become buttons that open a preview of the chunk (spec 11 §7).
	let body: HTMLElement | undefined = $state();
	let preview = $state<{ citation: KnowledgeCitation; top: number; left: number } | null>(null);

	$effect(() => {
		const el = body;
		const known = new Set(citations.map((c) => c.n));
		if (!el || known.size === 0) return;
		linkCitations(el, known, t('chat.citation.open'));
		const observer = new MutationObserver(() => linkCitations(el, known, t('chat.citation.open')));
		observer.observe(el, { childList: true, subtree: true, characterData: true });
		const onclick = (event: MouseEvent) => {
			const button = (event.target as HTMLElement).closest<HTMLButtonElement>('[data-cite]');
			if (!button || !el.contains(button)) return;
			const citation = citations.find((c) => c.n === Number(button.dataset.cite));
			if (!citation) return;
			const box = button.getBoundingClientRect();
			const host = el.getBoundingClientRect();
			preview =
				preview?.citation.n === citation.n
					? null
					: {
							citation,
							top: box.bottom - host.top + 4,
							left: Math.max(0, box.left - host.left - 16)
						};
		};
		el.addEventListener('click', onclick);
		return () => {
			observer.disconnect();
			el.removeEventListener('click', onclick);
		};
	});
</script>

<article
	class="flex flex-col gap-2"
	data-testid="assistant-message"
	data-seq={entry.seq}
	data-state={entry.state}
>
	{#if payload.reasoning && showReasoning}
		<div class="text-sm">
			<button
				type="button"
				class="inline-flex items-center gap-1.5 rounded-md py-0.5 text-muted-foreground hover:text-foreground"
				aria-expanded={reasoningOpen}
				onclick={() => (toggled = !reasoningOpen)}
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
		<div class="relative" bind:this={body}>
			<Markdown source={payload.text} {streaming} {openui} images={payload.images} />
			{#if preview}
				<div
					class="absolute z-20 w-96 max-w-full rounded-md border bg-surface p-3 text-sm shadow-lg"
					style:top="{preview.top}px"
					style:left="min({preview.left}px, max(0px, 100% - 24rem))"
					role="dialog"
					aria-label={t('chat.citation.title')}
					data-testid="citation-preview"
				>
					<div class="mb-1 flex items-start justify-between gap-2">
						<span class="text-xs font-medium">
							[{preview.citation.n}] {citationSource(preview.citation)}
						</span>
						<button
							type="button"
							class="text-xs text-muted-foreground hover:text-foreground"
							onclick={() => (preview = null)}
						>
							{t('common.close')}
						</button>
					</div>
					<p class="max-h-60 overflow-y-auto text-xs whitespace-pre-wrap text-muted-foreground">
						{preview.citation.text}
					</p>
				</div>
			{/if}
		</div>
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
