<script lang="ts">
	import { Pin } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { artifactEvents, artifactQueryKeys, listArtifacts } from '#lib/api/artifacts.ts';
	import { kindIcons } from '#lib/artifacts/kinds.ts';
	import Card from '#lib/components/ui/card.svelte';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { ago } from '#lib/i18n/format.ts';
	import WidgetSection from './widget-section.svelte';

	// The pinned artifacts (spec 14) as a list of links, newest first; kept live by the artifact events.

	let { title, limit = 6 }: { title?: string; limit?: number } = $props();

	const queryClient = useQueryClient();
	const hub = useHub();
	const filter = { pinned: true, archived: false };
	const pinned = createQuery(() => ({
		queryKey: [...artifactQueryKeys.list(filter), limit],
		queryFn: () => listArtifacts(filter, undefined, limit)
	}));

	$effect(() => {
		const refetch = () =>
			void queryClient.invalidateQueries({ queryKey: artifactQueryKeys.list(filter) });
		const offs = [...artifactEvents.map((type) => hub.on(type, refetch)), hub.onResynced(refetch)];
		return () => offs.forEach((off) => off());
	});
</script>

<WidgetSection title={title || t('layout.widget.pinnedArtifacts')} href="/artifacts">
	<Card class="flex-1 p-1" data-testid="pinned-artifacts-widget">
		{#if pinned.isError}
			<p role="alert" class="p-3 text-sm text-destructive">{pinned.error?.message}</p>
		{:else if pinned.data && pinned.data.items.length === 0}
			<p class="flex items-center gap-2 p-3 text-sm text-muted-foreground">
				<Pin class="size-4" />{t('layout.pinnedArtifacts.empty')}
			</p>
		{:else if pinned.data}
			<ul class="grid @xl:grid-cols-2">
				{#each pinned.data.items as artifact (artifact.id)}
					{@const Icon = kindIcons[artifact.kind]}
					<li>
						<a
							href="/artifacts/{artifact.id}"
							class="flex items-center gap-3 rounded-md px-3 py-2 hover:bg-muted/50"
							data-testid="pinned-artifact"
						>
							<Icon class="size-4 shrink-0 text-muted-foreground" />
							<span class="min-w-0 flex-1 truncate text-sm font-medium">{artifact.title}</span>
							<span class="shrink-0 text-xs text-muted-foreground">{ago(artifact.updatedAt)}</span>
						</a>
					</li>
				{/each}
			</ul>
		{:else}
			<p class="p-3 text-sm text-muted-foreground">{t('common.loading')}</p>
		{/if}
	</Card>
</WidgetSection>
