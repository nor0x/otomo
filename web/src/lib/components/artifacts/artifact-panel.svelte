<script lang="ts">
	import { ArrowLeft, FileStack, Pin } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { artifactQueryKeys, listArtifacts } from '#lib/api/artifacts.ts';
	import { followArtifactEvents } from '#lib/artifacts/events.svelte.ts';
	import { kindIcons } from '#lib/artifacts/kinds.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { ago } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import ArtifactViewer from './artifact-viewer.svelte';

	// The right panel's artifact view (spec 14 §7): the thread's artifacts, newest first, or one of them.

	let {
		threadId,
		artifactId,
		versionId
	}: { threadId: string | null; artifactId?: string; versionId?: string } = $props();

	followArtifactEvents();

	const filter = $derived({ threadId: threadId ?? undefined });
	const list = createQuery(() => ({
		queryKey: artifactQueryKeys.list(filter),
		queryFn: () => listArtifacts(filter, undefined, 100),
		enabled: !!threadId && !artifactId
	}));

	function open(id?: string) {
		shell.panel = { kind: 'artifacts', threadId, artifactId: id };
	}
</script>

<div class="flex h-full min-h-0 flex-col gap-3 overflow-auto" data-testid="artifact-panel">
	{#if artifactId}
		{#if threadId}
			<button
				type="button"
				class="flex w-fit items-center gap-1 text-sm text-muted-foreground hover:underline"
				onclick={() => open()}
			>
				<ArrowLeft class="size-4" />{t('artifacts.panel.back')}
			</button>
		{/if}
		{#key artifactId}
			<ArtifactViewer {artifactId} {versionId} compact ondeleted={() => open()} />
		{/key}
	{:else}
		<h2 class="flex items-center gap-2 text-sm font-semibold">
			<FileStack class="size-4" />{t('artifacts.panel.title')}
		</h2>
		{#if !threadId}
			<p class="text-sm text-muted-foreground">{t('artifacts.panel.noThread')}</p>
		{:else if list.isError}
			<p role="alert" class="text-sm text-destructive">{list.error?.message}</p>
		{:else if list.isSuccess && list.data.items.length === 0}
			<p class="text-sm text-muted-foreground">{t('artifacts.panel.empty')}</p>
		{:else if list.data}
			<ul class="flex flex-col gap-1">
				{#each list.data.items as artifact (artifact.id)}
					{@const Icon = kindIcons[artifact.kind]}
					<li>
						<button
							type="button"
							class="flex w-full items-center gap-3 rounded-md border p-2 text-left text-sm hover:bg-muted"
							data-testid="artifact-panel-item"
							onclick={() => open(artifact.id)}
						>
							<Icon class="size-4 shrink-0 text-muted-foreground" />
							<span class="min-w-0 flex-1">
								<span class="block truncate font-medium">{artifact.title}</span>
								<span class="block text-xs text-muted-foreground">
									{t(`artifacts.kind.${artifact.kind}`)} ·
									{t('artifacts.version.option', {
										number: artifact.currentVersion?.number ?? 0
									})} · {ago(artifact.updatedAt)}
								</span>
							</span>
							{#if artifact.pinned}<Pin class="size-3.5 text-muted-foreground" />{/if}
						</button>
					</li>
				{/each}
			</ul>
		{:else}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{/if}
	{/if}
</div>
