<script lang="ts">
	import { BookOpen, Plus } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { goto } from '$app/navigation';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import NewKnowledgeBaseDialog from '#lib/components/knowledge/new-knowledge-base-dialog.svelte';
	import StatusChip from '#lib/components/knowledge/status-chip.svelte';
	import {
		knowledgeQueryKeys,
		listKnowledgeBases,
		type KnowledgeBaseWithEtag
	} from '#lib/api/knowledge.ts';
	import { t } from '#lib/i18n/t.ts';

	// The knowledge bases of the workspace (spec 11 §7): documents, chunks, status and the agents using each.

	const queryClient = useQueryClient();
	const bases = createQuery(() => ({
		queryKey: knowledgeQueryKeys.all,
		queryFn: listKnowledgeBases
	}));

	let newOpen = $state(false);

	async function created(result: KnowledgeBaseWithEtag) {
		await queryClient.invalidateQueries({ queryKey: knowledgeQueryKeys.all });
		await goto(`/knowledge/${result.base.id}`);
	}
</script>

<PageHeader title={t('nav.knowledge')}>
	{#snippet actions()}
		<Button onclick={() => (newOpen = true)}><Plus />{t('knowledge.new.open')}</Button>
	{/snippet}
</PageHeader>

<div class="mx-auto flex max-w-5xl flex-col gap-4 p-4 sm:p-6">
	{#if bases.isError}
		<p role="alert" class="text-sm text-destructive">{bases.error?.message}</p>
	{:else if bases.isSuccess && bases.data.length === 0}
		<EmptyState icon={BookOpen} title={t('knowledge.empty.title')} body={t('knowledge.empty.body')}>
			<Button onclick={() => (newOpen = true)}><Plus />{t('knowledge.new.open')}</Button>
		</EmptyState>
	{:else if bases.data}
		<ul class="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
			{#each bases.data as kb (kb.id)}
				<li>
					<a href="/knowledge/{kb.id}" class="block h-full" data-testid="knowledge-base-card">
						<Card class="flex h-full flex-col gap-2 p-4 transition-colors hover:bg-muted/40">
							<div class="flex items-center justify-between gap-2">
								<span class="truncate font-medium">{kb.name}</span>
								<StatusChip kind="base" status={kb.status} />
							</div>
							{#if kb.description}
								<p class="line-clamp-3 text-sm text-muted-foreground">{kb.description}</p>
							{/if}
							<div
								class="mt-auto flex flex-wrap items-center gap-x-3 text-xs text-muted-foreground"
							>
								<span>{t('knowledge.documentCount', { count: String(kb.documentCount) })}</span>
								<span>{t('knowledge.chunkCount', { count: String(kb.chunkCount) })}</span>
								<span>
									{kb.usedBy.length
										? t('knowledge.usedBy', { agents: kb.usedBy.join(', ') })
										: t('knowledge.unused')}
								</span>
							</div>
						</Card>
					</a>
				</li>
			{/each}
		</ul>
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</div>

<NewKnowledgeBaseDialog bind:open={newOpen} oncreated={created} />
