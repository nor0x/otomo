<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import { knowledgeQueryKeys, listChunks, type KnowledgeDocument } from '#lib/api/knowledge.ts';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t } from '#lib/i18n/t.ts';

	// The chunks of a document as they are stored in the graph (for inspection). Document text is shown as plain text.

	let {
		open = $bindable(false),
		knowledgeBaseId,
		document
	}: { open?: boolean; knowledgeBaseId: string; document: KnowledgeDocument | null } = $props();

	const chunks = createQuery(() => ({
		queryKey: knowledgeQueryKeys.chunks(knowledgeBaseId, document?.id ?? ''),
		queryFn: () => listChunks(knowledgeBaseId, document!.id),
		enabled: open && document !== null
	}));
</script>

<Dialog bind:open title={t('knowledge.chunks.title')} side="right" class="w-[40rem]">
	<div class="flex h-full flex-col" data-testid="chunks-dialog">
		<div class="border-b p-4">
			<h2 class="text-base font-semibold">{t('knowledge.chunks.title')}</h2>
			<p class="truncate text-sm text-muted-foreground">{document?.title}</p>
		</div>
		<div class="flex-1 overflow-y-auto p-4">
			{#if chunks.isError}
				<p role="alert" class="text-sm text-destructive">{chunks.error?.message}</p>
			{:else if chunks.data}
				{#if chunks.data.length === 0}
					<p class="text-sm text-muted-foreground">{t('knowledge.chunks.none')}</p>
				{/if}
				<ol class="flex flex-col gap-3">
					{#each chunks.data as chunk (chunk.id)}
						<li class="rounded-md border p-3">
							<div class="mb-1 flex flex-wrap gap-x-3 text-xs text-muted-foreground">
								<span>#{chunk.index + 1}</span>
								<span>{t('knowledge.chunks.tokens', { count: String(chunk.tokenCount) })}</span>
								{#if chunk.page != null}<span>
										{t('knowledge.page', { page: String(chunk.page) })}
									</span>{/if}
								{#if chunk.headings.length}<span class="truncate">
										{chunk.headings.join(' › ')}
									</span>{/if}
							</div>
							<p class="text-sm whitespace-pre-wrap">{chunk.text}</p>
						</li>
					{/each}
				</ol>
			{:else}
				<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
			{/if}
		</div>
	</div>
</Dialog>
