<script lang="ts">
	import type { Snippet } from 'svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import {
		artifactQueryKeys,
		fetchArtifactText,
		maxTextBytes,
		type ArtifactFile
	} from '#lib/api/artifacts.ts';
	import { t } from '#lib/i18n/t.ts';
	import DownloadPrompt from './download-prompt.svelte';

	// Loads one file of a version as text (versions never change, so it is cached for good) and renders `children`
	// with it. Files over `maxTextBytes` are offered as a download instead.

	let {
		artifactId,
		version,
		file,
		children
	}: { artifactId: string; version: number; file: ArtifactFile; children: Snippet<[string]> } =
		$props();

	const tooLarge = $derived(file.sizeBytes > maxTextBytes);
	const text = createQuery(() => ({
		queryKey: artifactQueryKeys.text(artifactId, version, file.path),
		queryFn: () => fetchArtifactText(artifactId, version, file.path),
		enabled: !tooLarge,
		staleTime: Infinity
	}));
</script>

{#if tooLarge}
	<DownloadPrompt {artifactId} {version} {file} reason={t('artifacts.renderer.tooLarge')} />
{:else if text.isError}
	<p role="alert" class="text-sm text-destructive">{text.error?.message}</p>
{:else if text.data !== undefined}
	{@render children(text.data)}
{:else}
	<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
{/if}
