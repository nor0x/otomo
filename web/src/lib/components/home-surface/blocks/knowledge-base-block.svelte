<script lang="ts">
	import { goto } from '$app/navigation';
	import { Search } from '@lucide/svelte';
	import { useHomeData } from '#lib/home/data.svelte.ts';
	import { ago, formatNumber } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// `knowledge-base` (spec 26 §5.4): a knowledge base (by ID or name) with its stats and a search box that opens
	// the base's search with the query.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const home = useHomeData(['knowledge', 'agents']);
	const base = $derived(
		home.data.knowledge?.bases.find((b) => b.id === options.base || b.name === options.base)
	);
	let query = $state('');

	function search(event: SubmitEvent) {
		event.preventDefault();
		if (!base || !query.trim()) return;
		void goto(`/knowledge/${base.id}/search?q=${encodeURIComponent(query.trim())}`);
	}
</script>

{#if !home.data.knowledge}
	<BlockNote kind="loading">{t('common.loading')}</BlockNote>
{:else if !base}
	<BlockNote kind="notFound">{t('home.knowledge.notFound')}</BlockNote>
{:else}
	<div class="flex flex-col gap-2" data-testid="home-knowledge-base">
		<a href="/knowledge/{base.id}" class="font-medium hover:underline">{base.name}</a>
		<span class="text-xs text-muted-foreground">
			{t('home.knowledge.stats', {
				documents: formatNumber(base.documents),
				agents: base.agentIds.length,
				updated: ago(base.updatedAt)
			})}
		</span>
		{#if options.search !== false}
			<form class="flex items-center gap-1" onsubmit={search} role="search">
				<input
					class="h-8 min-w-0 flex-1 rounded-md border bg-surface px-2 text-sm"
					placeholder={t('home.knowledge.search')}
					aria-label={t('home.knowledge.search')}
					bind:value={query}
				/>
				<button
					type="submit"
					class="rounded-md border p-1.5"
					aria-label={t('home.knowledge.search')}
				>
					<Search class="size-4" />
				</button>
			</form>
		{/if}
	</div>
{/if}
