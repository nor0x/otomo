<script lang="ts">
	import { ChevronRight } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import {
		artifactQueryKeys,
		getArtifact,
		getArtifactVersion,
		type ArtifactPublishedPayload
	} from '#lib/api/artifacts.ts';
	import { entryFile } from '#lib/artifacts/files.ts';
	import OpenUiRenderer from '#lib/artifacts/renderers/openui-renderer.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { kindIcons } from '#lib/artifacts/kinds.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	// An `artifact.published` entry in the chat (spec 14 §7): opens the artifact, at that version, in the side panel.

	let { payload }: { payload: ArtifactPublishedPayload } = $props();

	const Icon = $derived(kindIcons[payload.kind] ?? kindIcons.Custom);
	const open = () =>
		shell.openArtifacts(
			page.params.threadId ?? null,
			payload.artifactId,
			payload.artifactVersionId
		);

	// An interactive UI shows inline at a fixed height, with "Open" (spec 27 §6.6).
	const inline = $derived(payload.kind === 'OpenUi');
	const detail = createQuery(() => ({
		queryKey: artifactQueryKeys.detail(payload.artifactId),
		queryFn: () => getArtifact(payload.artifactId),
		enabled: inline
	}));
	const number = $derived(
		detail.data?.versions.find((v) => v.id === payload.artifactVersionId)?.number ?? null
	);
	const versionQuery = createQuery(() => ({
		queryKey: artifactQueryKeys.version(payload.artifactId, number ?? 0),
		queryFn: () => getArtifactVersion(payload.artifactId, number!),
		enabled: inline && number !== null,
		staleTime: Infinity
	}));
	const version = $derived(versionQuery.data);
	const file = $derived(version ? entryFile(version.files, version.entryPath) : undefined);
</script>

{#snippet heading()}
	<span class="rounded-md bg-accent p-2 text-accent-foreground"><Icon class="size-4" /></span>
	<span class="min-w-0 flex-1">
		<span class="block truncate font-medium">{payload.title}</span>
		<span class="block text-xs text-muted-foreground">
			{t('artifacts.card.published', { kind: t(`artifacts.kind.${payload.kind}`) })}
		</span>
	</span>
{/snippet}

{#if inline}
	<div
		class="flex w-full flex-col gap-3 rounded-lg border bg-surface p-3 text-sm"
		data-testid="artifact-card"
		data-kind={payload.kind}
	>
		<div class="flex items-center gap-3">
			{@render heading()}
			<Button variant="secondary" size="sm" onclick={open} data-testid="artifact-card-open">
				{t('openui.open')}
			</Button>
		</div>
		{#if detail.data && version && file}
			<div class="h-72 overflow-auto rounded-md border p-3" data-testid="artifact-card-preview">
				<OpenUiRenderer
					artifactId={payload.artifactId}
					agentId={detail.data.agentId}
					threadId={detail.data.threadId ?? null}
					version={version.number}
					{file}
				/>
			</div>
		{:else if detail.isError}
			<p role="alert" class="text-xs text-destructive">{detail.error?.message}</p>
		{/if}
	</div>
{:else}
	<button
		type="button"
		class="flex w-full items-center gap-3 rounded-lg border bg-surface p-3 text-left text-sm transition-colors hover:bg-muted/50"
		data-testid="artifact-card"
		data-kind={payload.kind}
		onclick={open}
	>
		{@render heading()}
		<ChevronRight class="size-4 text-muted-foreground" />
	</button>
{/if}
