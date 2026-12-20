<script lang="ts">
	import {
		artifactFileUrl,
		type ArtifactDetail,
		type ArtifactVersion
	} from '#lib/api/artifacts.ts';
	import { t } from '#lib/i18n/t.ts';
	import { entryFile } from '../files.ts';
	import ChartRenderer from './chart-renderer.svelte';
	import CodeRenderer from './code-renderer.svelte';
	import CustomRenderer from './custom-renderer.svelte';
	import HtmlRenderer from './html-renderer.svelte';
	import JsonRenderer from './json-renderer.svelte';
	import MarkdownRenderer from './markdown-renderer.svelte';
	import OfficeRenderer from './office-renderer.svelte';
	import OpenUiRenderer from './openui-renderer.svelte';
	import PdfRenderer from './pdf-renderer.svelte';

	// Picks the renderer of an artifact version by its kind (spec 14 §7).

	let {
		artifact,
		version,
		surface = 'artifact'
	}: {
		artifact: ArtifactDetail;
		version: ArtifactVersion;
		/** `widget` in the home widget and block: a UI's `@ToAssistant` only prefills the composer (spec 27 §6.3). */
		surface?: 'artifact' | 'widget';
	} = $props();

	const file = $derived(entryFile(version.files, version.entryPath));
	const n = $derived(version.number);
</script>

<div data-testid="artifact-renderer" data-kind={artifact.kind}>
	{#if !file}
		<p class="text-sm text-muted-foreground">{t('artifacts.empty')}</p>
	{:else if artifact.kind === 'Code'}
		<CodeRenderer
			artifactId={artifact.id}
			agentId={artifact.agentId}
			title={artifact.title}
			{version}
		/>
	{:else if artifact.kind === 'Markdown'}
		<MarkdownRenderer artifactId={artifact.id} version={n} {file} />
	{:else if artifact.kind === 'Chart'}
		<ChartRenderer artifactId={artifact.id} version={n} {file} />
	{:else if artifact.kind === 'Html'}
		<HtmlRenderer artifactId={artifact.id} version={n} {file} />
	{:else if artifact.kind === 'Pdf'}
		<PdfRenderer url={artifactFileUrl(artifact.id, n, file.path)} label={artifact.title} />
	{:else if artifact.kind === 'Docx' || artifact.kind === 'Xlsx' || artifact.kind === 'Pptx'}
		<OfficeRenderer artifactId={artifact.id} {version} {file} />
	{:else if artifact.kind === 'OpenUi'}
		<OpenUiRenderer
			artifactId={artifact.id}
			agentId={artifact.agentId}
			threadId={artifact.threadId ?? null}
			version={n}
			{file}
			{surface}
		/>
	{:else if artifact.kind === 'Json'}
		<JsonRenderer artifactId={artifact.id} version={n} {file} />
	{:else}
		<CustomRenderer artifactId={artifact.id} version={n} {file} />
	{/if}
</div>
