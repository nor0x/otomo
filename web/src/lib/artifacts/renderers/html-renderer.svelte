<script lang="ts">
	import { artifactFileUrl, type ArtifactFile } from '#lib/api/artifacts.ts';
	import { getConnection } from '#lib/api/client.ts';
	import { t } from '#lib/i18n/t.ts';
	import FileText from './file-text.svelte';

	// HTML (and other active content) is untrusted (spec 14 §8): it only ever runs in an iframe with
	// sandbox="allow-scripts" and never allow-same-origin, so it gets an opaque origin without access to otomo's
	// cookies, storage or DOM. The files endpoint also sends `CSP: sandbox allow-scripts`.
	// The browser loads the file from the files endpoint with the session cookie. Native apps authenticate with a
	// bearer token an iframe cannot send, so they fetch the page and pass it as `srcdoc` (same sandbox); relative
	// subresources do not load there (spec 14 §9.1).

	let { artifactId, version, file }: { artifactId: string; version: number; file: ArtifactFile } =
		$props();

	const usesToken = !!getConnection().token;
</script>

{#if usesToken}
	<FileText {artifactId} {version} {file}>
		{#snippet children(text: string)}
			<iframe
				class="h-[70vh] w-full rounded-md border bg-white"
				title={t('artifacts.html.frame', { path: file.path })}
				sandbox="allow-scripts"
				referrerpolicy="no-referrer"
				srcdoc={text}
				data-testid="artifact-html"
			></iframe>
		{/snippet}
	</FileText>
{:else}
	<iframe
		class="h-[70vh] w-full rounded-md border bg-white"
		title={t('artifacts.html.frame', { path: file.path })}
		sandbox="allow-scripts"
		referrerpolicy="no-referrer"
		src={artifactFileUrl(artifactId, version, file.path)}
		data-testid="artifact-html"
	></iframe>
{/if}
