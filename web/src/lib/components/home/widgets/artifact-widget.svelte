<script lang="ts">
	import { FileX } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import {
		artifactEvents,
		artifactQueryKeys,
		getArtifact,
		getArtifactVersion,
		type ArtifactEvent
	} from '#lib/api/artifacts.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import ArtifactRenderer from '#lib/artifacts/renderers/artifact-renderer.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { ago } from '#lib/i18n/format.ts';
	import WidgetSection from './widget-section.svelte';

	// The latest version of one artifact (spec 20 §4.1), e.g. a daily report a job publishes: the spec 14 renderer,
	// refreshed when the artifact gets a new version.

	let { title, artifactId }: { title?: string; artifactId: string } = $props();

	const queryClient = useQueryClient();
	const hub = useHub();
	const detail = createQuery(() => ({
		queryKey: artifactQueryKeys.detail(artifactId),
		queryFn: () => getArtifact(artifactId),
		retry: (count, error) => !(error instanceof ApiError && error.status === 404) && count < 2
	}));
	const number = $derived(detail.data?.currentVersion?.number ?? null);
	const version = createQuery(() => ({
		queryKey: artifactQueryKeys.version(artifactId, number ?? 0),
		queryFn: () => getArtifactVersion(artifactId, number!),
		enabled: number !== null
	}));
	const missing = $derived(detail.error instanceof ApiError && detail.error.status === 404);

	$effect(() => {
		const id = artifactId;
		const offs = [
			...artifactEvents.map((type) =>
				hub.on<ArtifactEvent>(type, (event) => {
					if (event.data.artifactId === id)
						void queryClient.invalidateQueries({ queryKey: artifactQueryKeys.detail(id) });
				})
			),
			hub.onResynced(
				() => void queryClient.invalidateQueries({ queryKey: artifactQueryKeys.detail(id) })
			)
		];
		return () => offs.forEach((off) => off());
	});
</script>

<WidgetSection
	title={title || detail.data?.title || t('layout.widget.artifact')}
	href={missing ? undefined : `/artifacts/${artifactId}`}
>
	{#snippet actions()}
		{#if detail.data?.currentVersion}
			<span class="shrink-0 text-xs text-muted-foreground">
				{t('artifacts.version.option', { number: detail.data.currentVersion.number })} ·
				{ago(detail.data.currentVersion.createdAt)}
			</span>
		{/if}
	{/snippet}
	<Card
		class="max-h-[32rem] min-h-24 flex-1 overflow-auto p-4"
		data-testid="artifact-widget"
		data-artifact={artifactId}
	>
		{#if missing}
			<p class="flex items-center gap-2 text-sm text-muted-foreground">
				<FileX class="size-4" />{t('layout.artifact.missing')}
			</p>
		{:else if detail.isError}
			<p role="alert" class="text-sm text-destructive">{detail.error?.message}</p>
		{:else if detail.data && !detail.data.currentVersion}
			<p class="text-sm text-muted-foreground">{t('artifacts.empty')}</p>
		{:else if detail.data && version.data}
			<ArtifactRenderer artifact={detail.data} version={version.data} surface="widget" />
		{:else}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{/if}
	</Card>
</WidgetSection>
