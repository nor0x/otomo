<script lang="ts">
	import { onMount } from 'svelte';
	import { ArrowLeft } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import DocumentsTab from '#lib/components/knowledge/documents-tab.svelte';
	import GraphExplorer from '#lib/components/knowledge/graph-explorer.svelte';
	import SearchPlayground from '#lib/components/knowledge/search-playground.svelte';
	import SettingsTab from '#lib/components/knowledge/settings-tab.svelte';
	import StatusChip from '#lib/components/knowledge/status-chip.svelte';
	import {
		getKnowledgeBase,
		knowledgeQueryKeys,
		knowledgeTopic,
		type KnowledgeBaseWithEtag,
		type KnowledgeDocumentEvent
	} from '#lib/api/knowledge.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// A knowledge base (spec 11 §7): documents, search playground, graph explorer and settings.

	const tabs = ['documents', 'search', 'graph', 'settings'] as const;
	type Tab = (typeof tabs)[number];

	const hub = useHub();
	const queryClient = useQueryClient();
	const id = $derived(page.params.kbId ?? '');
	const tab = $derived<Tab>(
		tabs.includes(page.params.tab as Tab) ? (page.params.tab as Tab) : 'documents'
	);
	const detail = createQuery(() => ({
		queryKey: knowledgeQueryKeys.detail(id),
		queryFn: () => getKnowledgeBase(id),
		// A reindex has no events: follow it until the base is ready again.
		refetchInterval: (query: { state: { data?: KnowledgeBaseWithEtag } }) =>
			query.state.data?.base.status === 'Indexing' ? 2000 : false
	}));
	let settingsKey = $state(0);

	onMount(() => {
		const refresh = () => {
			void queryClient.invalidateQueries({ queryKey: knowledgeQueryKeys.detail(id) });
			void queryClient.invalidateQueries({ queryKey: knowledgeQueryKeys.documents(id) });
		};
		// Documents loaded before the server sent this base's events may have changed since.
		const offTopic = hub.subscribe([knowledgeTopic(id)], refresh);
		const offEvent = hub.on<KnowledgeDocumentEvent>('knowledge.document', (event) => {
			if (event.data.knowledgeBaseId !== id) return;
			void queryClient.invalidateQueries({ queryKey: knowledgeQueryKeys.documents(id) });
			if (event.data.status === 'Ready' || event.data.status === 'Failed') {
				void queryClient.invalidateQueries({ queryKey: knowledgeQueryKeys.detail(id) });
				void queryClient.invalidateQueries({ queryKey: knowledgeQueryKeys.all, exact: true });
			}
		});
		const offReconnect = hub.onResynced(refresh);
		return () => {
			offTopic();
			offEvent();
			offReconnect();
		};
	});

	async function saved(result?: KnowledgeBaseWithEtag) {
		if (result) queryClient.setQueryData(knowledgeQueryKeys.detail(id), result);
		await queryClient.invalidateQueries({ queryKey: knowledgeQueryKeys.detail(id) });
		await queryClient.invalidateQueries({ queryKey: knowledgeQueryKeys.all, exact: true });
		settingsKey++;
	}

	async function deleted() {
		queryClient.removeQueries({ queryKey: knowledgeQueryKeys.detail(id) });
		await queryClient.invalidateQueries({ queryKey: knowledgeQueryKeys.all });
		await goto('/knowledge');
	}
</script>

<PageHeader title={detail.data?.base.name ?? t('nav.knowledge')} />

<div class="mx-auto flex max-w-6xl flex-col gap-4 p-4 sm:p-6">
	<a
		href="/knowledge"
		class="flex w-fit items-center gap-1 text-sm text-muted-foreground hover:underline"
	>
		<ArrowLeft class="size-4" />{t('knowledge.back')}
	</a>
	{#if detail.isError}
		<p role="alert" class="text-sm text-destructive">{detail.error?.message}</p>
	{:else if detail.data}
		{@const kb = detail.data.base}
		<div class="flex flex-wrap items-center gap-3">
			<StatusChip kind="base" status={kb.status} />
			<span class="text-sm text-muted-foreground">
				{t('knowledge.documentCount', { count: kb.documentCount })} ·
				{t('knowledge.chunkCount', { count: kb.chunkCount })}
			</span>
		</div>
		{#if kb.description}<p class="text-sm text-muted-foreground">{kb.description}</p>{/if}
		<nav class="flex gap-1 border-b" aria-label={t('knowledge.tabs.label')}>
			{#each tabs as item (item)}
				<a
					href="/knowledge/{kb.id}/{item === 'documents' ? '' : item}"
					class={cn(
						'-mb-px border-b-2 px-3 py-2 text-sm',
						item === tab
							? 'border-primary font-medium text-foreground'
							: 'border-transparent text-muted-foreground hover:text-foreground'
					)}
					aria-current={item === tab ? 'page' : undefined}
				>
					{t(`knowledge.tabs.${item}`)}
				</a>
			{/each}
		</nav>
		{#if tab === 'documents'}
			<DocumentsTab {kb} />
		{:else if tab === 'search'}
			<SearchPlayground {kb} initialQuery={page.url.searchParams.get('q') ?? ''} />
		{:else if tab === 'graph'}
			{#key kb.id}<GraphExplorer {kb} />{/key}
		{:else}
			{#key settingsKey}
				<SettingsTab {kb} etag={detail.data.etag} onsaved={saved} ondeleted={deleted} />
			{/key}
		{/if}
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</div>
