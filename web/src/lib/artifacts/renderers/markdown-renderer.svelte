<script lang="ts">
	import type { ArtifactFile } from '#lib/api/artifacts.ts';
	import Markdown from '#lib/components/markdown/markdown.svelte';
	import FileText from './file-text.svelte';

	// Markdown artifacts use the chat's renderer (sanitized HTML, Shiki, KaTeX, Mermaid).

	let { artifactId, version, file }: { artifactId: string; version: number; file: ArtifactFile } =
		$props();
</script>

<FileText {artifactId} {version} {file}>
	{#snippet children(text: string)}
		<div data-testid="artifact-markdown"><Markdown source={text} /></div>
	{/snippet}
</FileText>
