<script lang="ts">
	import {
		artifactPreviewUrl,
		type ArtifactFile,
		type ArtifactVersion
	} from '#lib/api/artifacts.ts';
	import { t } from '#lib/i18n/t.ts';
	import DownloadPrompt from './download-prompt.svelte';
	import PdfRenderer from './pdf-renderer.svelte';

	// Word, Excel and PowerPoint files: the PDF preview the sandbox made with LibreOffice (spec 14 §5.4), and the
	// file as a download. Without a preview (no office-convert capability, or still converting) only the download.

	let {
		artifactId,
		version,
		file
	}: { artifactId: string; version: ArtifactVersion; file: ArtifactFile } = $props();
</script>

<div class="flex flex-col gap-3" data-testid="artifact-office">
	{#if version.hasPreview}
		<PdfRenderer
			url={artifactPreviewUrl(artifactId, version.number)}
			label={t('artifacts.office.preview')}
		/>
	{:else}
		<DownloadPrompt
			{artifactId}
			version={version.number}
			{file}
			reason={t('artifacts.office.noPreview')}
		/>
	{/if}
</div>
