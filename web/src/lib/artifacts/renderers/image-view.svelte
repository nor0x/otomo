<script lang="ts">
	import { artifactFileUrl, artifactObjectUrl, type ArtifactFile } from '#lib/api/artifacts.ts';

	// An image file, loaded with the connection's credentials into an object URL. SVG shown as an <img> runs no
	// scripts.

	let { artifactId, version, file }: { artifactId: string; version: number; file: ArtifactFile } =
		$props();

	let src = $state<string | null>(null);
	let error = $state<string | null>(null);

	$effect(() => {
		let url: string | null = null;
		let gone = false;
		artifactObjectUrl(artifactFileUrl(artifactId, version, file.path))
			.then((u) => {
				if (gone) URL.revokeObjectURL(u);
				else src = url = u;
			})
			.catch((e: unknown) => (error = e instanceof Error ? e.message : String(e)));
		return () => {
			gone = true;
			if (url) URL.revokeObjectURL(url);
		};
	});
</script>

{#if error}
	<p role="alert" class="text-sm text-destructive">{error}</p>
{:else if src}
	<img {src} alt={file.path} class="mx-auto max-h-[70vh] max-w-full" data-testid="artifact-image" />
{/if}
