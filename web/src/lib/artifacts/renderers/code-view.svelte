<script lang="ts">
	import type { ArtifactFile } from '#lib/api/artifacts.ts';
	import Markdown from '#lib/components/markdown/markdown.svelte';
	import { fence, languageOf } from '../files.ts';
	import FileText from './file-text.svelte';

	// One text file, highlighted by Shiki through the markdown renderer (a fence the file cannot close).

	let { artifactId, version, file }: { artifactId: string; version: number; file: ArtifactFile } =
		$props();
</script>

<FileText {artifactId} {version} {file}>
	{#snippet children(text: string)}
		<div data-testid="artifact-code" data-path={file.path}>
			<Markdown source={fence(text, languageOf(file.path))} />
		</div>
	{/snippet}
</FileText>
