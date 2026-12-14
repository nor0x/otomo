<script lang="ts">
	import { artifactFileUrl, isActiveContent, type ArtifactFile } from '#lib/api/artifacts.ts';
	import { isTextMime } from '../files.ts';
	import CodeView from './code-view.svelte';
	import DownloadPrompt from './download-prompt.svelte';
	import HtmlRenderer from './html-renderer.svelte';
	import ImageView from './image-view.svelte';
	import PdfRenderer from './pdf-renderer.svelte';

	// Custom artifacts by MIME type (spec 14 §7): images, HTML in the sandboxed frame, PDFs, text; else a download.

	let { artifactId, version, file }: { artifactId: string; version: number; file: ArtifactFile } =
		$props();

	const type = $derived(file.mimeType.split(';')[0].trim().toLowerCase());
</script>

{#if type.startsWith('image/')}
	<ImageView {artifactId} {version} {file} />
{:else if type === 'text/html' || type === 'application/xhtml+xml'}
	<HtmlRenderer {artifactId} {version} {file} />
{:else if type === 'application/pdf'}
	<PdfRenderer url={artifactFileUrl(artifactId, version, file.path)} label={file.path} />
{:else if isTextMime(type) && !isActiveContent(type)}
	<CodeView {artifactId} {version} {file} />
{:else}
	<DownloadPrompt {artifactId} {version} {file} />
{/if}
