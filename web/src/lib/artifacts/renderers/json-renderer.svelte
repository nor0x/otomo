<script lang="ts">
	import type { ArtifactFile } from '#lib/api/artifacts.ts';
	import { t } from '#lib/i18n/t.ts';
	import FileText from './file-text.svelte';
	import JsonNode from './json-node.svelte';

	// JSON artifacts as a collapsible tree; a file that does not parse is shown as text.

	let { artifactId, version, file }: { artifactId: string; version: number; file: ArtifactFile } =
		$props();

	function parse(text: string): { ok: true; value: unknown } | { ok: false } {
		try {
			return { ok: true, value: JSON.parse(text) as unknown };
		} catch {
			return { ok: false };
		}
	}
</script>

<FileText {artifactId} {version} {file}>
	{#snippet children(text: string)}
		{@const parsed = parse(text)}
		<div class="overflow-auto rounded-md border p-2" data-testid="artifact-json">
			{#if parsed.ok}
				<JsonNode name={null} value={parsed.value} />
			{:else}
				<p role="alert" class="mb-2 text-sm text-destructive">{t('artifacts.json.invalid')}</p>
				<pre class="text-xs whitespace-pre-wrap">{text}</pre>
			{/if}
		</div>
	{/snippet}
</FileText>
