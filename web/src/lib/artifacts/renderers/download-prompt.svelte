<script lang="ts">
	import { Download, FileQuestion } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import {
		artifactFileUrl,
		fetchArtifactResource,
		formatBytes,
		type ArtifactFile
	} from '#lib/api/artifacts.ts';
	import { saveBlob } from '#lib/api/sandboxes.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';

	// A file otomo does not show: its name, size and a download button.

	let {
		artifactId,
		version,
		file,
		reason
	}: { artifactId: string; version: number; file: ArtifactFile; reason?: string } = $props();

	let busy = $state(false);

	async function download() {
		busy = true;
		try {
			const url = `${artifactFileUrl(artifactId, version, file.path)}?download=true`;
			const response = await fetchArtifactResource(url);
			saveBlob(await response.blob(), file.path.split('/').pop() ?? file.path);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		} finally {
			busy = false;
		}
	}
</script>

<div
	class="flex flex-col items-center gap-3 rounded-lg border border-dashed p-6 text-center text-sm"
	data-testid="artifact-download-prompt"
>
	<FileQuestion class="size-6 text-muted-foreground" />
	<div>
		<p class="font-mono break-all">{file.path}</p>
		<p class="text-xs text-muted-foreground">{file.mimeType} · {formatBytes(file.sizeBytes)}</p>
	</div>
	{#if reason}<p class="text-muted-foreground">{reason}</p>{/if}
	<Button variant="outline" size="sm" disabled={busy} onclick={download}>
		<Download />{t('artifacts.download')}
	</Button>
</div>
