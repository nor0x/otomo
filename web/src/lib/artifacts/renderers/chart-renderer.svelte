<script lang="ts">
	import { mode } from 'mode-watcher';
	import type { ArtifactFile } from '#lib/api/artifacts.ts';
	import { t } from '#lib/i18n/t.ts';
	import { parseSpec, renderChart } from '../chart.ts';
	import FileText from './file-text.svelte';

	// Chart artifacts: a Vega-Lite spec, rendered by vega-embed (loaded on first use, see chart.ts).

	let { artifactId, version, file }: { artifactId: string; version: number; file: ArtifactFile } =
		$props();
</script>

<FileText {artifactId} {version} {file}>
	{#snippet children(text: string)}
		{@const parsed = parseSpec(text)}
		{#if parsed.ok}
			<div
				class="w-full overflow-auto"
				data-testid="artifact-chart"
				{@attach (element: HTMLElement) => {
					let dispose: (() => void) | undefined;
					let gone = false;
					element.dataset.state = 'loading';
					renderChart(
						element,
						parsed.spec,
						{ artifactId, version, path: file.path },
						mode.current === 'dark'
					)
						.then((free) => {
							if (gone) free();
							else {
								dispose = free;
								element.dataset.state = 'ready';
							}
						})
						.catch((error: unknown) => {
							element.dataset.state = 'error';
							element.textContent = `${t('artifacts.chart.failed')} ${error instanceof Error ? error.message : ''}`;
						});
					return () => {
						gone = true;
						dispose?.();
					};
				}}
			></div>
		{:else}
			<p role="alert" class="text-sm text-destructive">{t('artifacts.chart.invalid')}</p>
		{/if}
	{/snippet}
</FileText>
