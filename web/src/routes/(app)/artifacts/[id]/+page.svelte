<script lang="ts">
	import { ArrowLeft } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import { artifactQueryKeys, getArtifact } from '#lib/api/artifacts.ts';
	import { followArtifactEvents } from '#lib/artifacts/events.svelte.ts';
	import ArtifactViewer from '#lib/components/artifacts/artifact-viewer.svelte';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import { t } from '#lib/i18n/t.ts';

	// One artifact (spec 14 §7): `/artifacts/{id}?version=n`, the URL `publish_artifact` returns.

	followArtifactEvents();

	const id = $derived(page.params.id ?? '');
	const version = $derived(Number(page.url.searchParams.get('version')) || undefined);
	const detail = createQuery(() => ({
		queryKey: artifactQueryKeys.detail(id),
		queryFn: () => getArtifact(id)
	}));

	function showVersion(number: number) {
		void goto(`/artifacts/${id}?version=${number}`, { replaceState: true });
	}
</script>

<PageHeader title={detail.data?.title ?? t('nav.artifacts')} />

<div class="mx-auto flex max-w-6xl flex-col gap-4 p-4 sm:p-6">
	<a
		href="/artifacts"
		class="flex w-fit items-center gap-1 text-sm text-muted-foreground hover:underline"
	>
		<ArrowLeft class="size-4" />{t('artifacts.back')}
	</a>
	{#key id}
		<ArtifactViewer
			artifactId={id}
			{version}
			onversion={showVersion}
			ondeleted={() => goto('/artifacts')}
		/>
	{/key}
</div>
