<script lang="ts">
	import { untrack } from 'svelte';
	import { Search } from '@lucide/svelte';
	import {
		highlight,
		hitSource,
		retrievalModes,
		searchKnowledge,
		type KnowledgeBase,
		type KnowledgeSearchResult,
		type RetrievalMode
	} from '#lib/api/knowledge.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Search playground (spec 11 §7): the same retrieval the agent uses, with scores, highlighted text and entities.
	// Document text is shown as plain text (untrusted data, D16).

	let { kb, initialQuery = '' }: { kb: KnowledgeBase; initialQuery?: string } = $props();

	// A home `knowledge-base` block opens the search with its query (spec 26 §5.4).
	// svelte-ignore state_referenced_locally
	let query = $state(initialQuery);
	let mode = $state<RetrievalMode>('Auto');
	let topK = $state(8);
	let busy = $state(false);
	let error = $state('');
	let result = $state<KnowledgeSearchResult | null>(null);
	let searched = $state('');

	$effect(() => {
		if (initialQuery) untrack(() => void run());
	});

	async function search(event: SubmitEvent) {
		event.preventDefault();
		await run();
	}

	async function run() {
		if (!query.trim()) return;
		busy = true;
		error = '';
		try {
			result = await searchKnowledge(kb.id, query.trim(), mode, topK);
			searched = query.trim();
		} catch (e) {
			error = e instanceof ApiError ? (e.detail ?? e.title) : String(e);
		} finally {
			busy = false;
		}
	}
</script>

<div class="flex flex-col gap-4" data-testid="knowledge-search">
	<form class="flex flex-wrap items-end gap-3" onsubmit={search}>
		<div class="flex min-w-60 flex-1 flex-col gap-1.5">
			<Label for="kb-search-query">{t('knowledge.search.query')}</Label>
			<Input
				id="kb-search-query"
				type="search"
				bind:value={query}
				placeholder={t('knowledge.search.placeholder')}
			/>
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="kb-search-mode">{t('knowledge.search.mode')}</Label>
			<select
				id="kb-search-mode"
				class="h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
				bind:value={mode}
			>
				{#each retrievalModes as m (m)}
					<option value={m}>{t(`knowledge.search.modes.${m}`)}</option>
				{/each}
			</select>
		</div>
		<div class="flex w-20 flex-col gap-1.5">
			<Label for="kb-search-topk">{t('knowledge.search.topK')}</Label>
			<Input id="kb-search-topk" type="number" min={1} max={50} bind:value={topK} />
		</div>
		<Button type="submit" disabled={busy || !query.trim()}>
			<Search />{t('knowledge.search.run')}
		</Button>
	</form>
	{#if mode === 'Graph' && !kb.graphExtraction.enabled}
		<p class="text-xs text-muted-foreground">{t('knowledge.search.graphOff')}</p>
	{/if}
	{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}

	{#if result}
		{#if result.hits.length === 0}
			<p class="text-sm text-muted-foreground" data-testid="knowledge-search-empty">
				{t('knowledge.search.noHits')}
			</p>
		{/if}
		<div class="grid gap-4 lg:grid-cols-[1fr_18rem]">
			<ol class="flex flex-col gap-3">
				{#each result.hits as hit, i (hit.chunkId)}
					<li class="rounded-md border p-3" data-testid="knowledge-search-hit">
						<div class="mb-1 flex items-baseline justify-between gap-2">
							<span class="truncate text-sm font-medium">[{i + 1}] {hitSource(hit)}</span>
							<span
								class="shrink-0 font-mono text-xs text-muted-foreground"
								title={t('knowledge.search.score')}
							>
								{hit.score.toFixed(3)}
							</span>
						</div>
						<p class="line-clamp-6 text-sm whitespace-pre-wrap text-muted-foreground">
							{#each highlight(hit.text, searched) as part, j (j)}
								{#if part.match}<mark class="rounded-sm bg-amber-300/40 text-foreground">
										{part.text}
									</mark>{:else}{part.text}{/if}
							{/each}
						</p>
					</li>
				{/each}
			</ol>
			{#if result.entities.length}
				<aside class="flex flex-col gap-2" data-testid="knowledge-search-entities">
					<h3 class="text-sm font-medium">{t('knowledge.search.entities')}</h3>
					{#each result.entities as entity (entity.entityId)}
						<div class="rounded-md border p-3 text-sm">
							<div class="flex items-center justify-between gap-2">
								<span class="font-medium">{entity.name}</span>
								<span class="text-xs text-muted-foreground">{entity.type}</span>
							</div>
							{#if entity.description}
								<p class="mt-1 line-clamp-4 text-xs whitespace-pre-wrap text-muted-foreground">
									{entity.description}
								</p>
							{/if}
							{#if entity.relations.length}
								<ul class="mt-2 flex flex-col gap-0.5 text-xs">
									{#each entity.relations as relation, k (k)}
										<li>
											<span class="font-mono">{relation.type}</span> → {relation.target}
										</li>
									{/each}
								</ul>
							{/if}
						</div>
					{/each}
				</aside>
			{/if}
		</div>
	{/if}
</div>
