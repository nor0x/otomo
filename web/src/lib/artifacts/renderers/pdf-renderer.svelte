<script lang="ts">
	import { fetchArtifactBytes } from '#lib/api/artifacts.ts';
	import { t } from '#lib/i18n/t.ts';
	import { renderPdf } from '../pdf.ts';

	// PDFs (and the PDF previews of office files) rendered page by page with pdf.js, loaded on first use.

	let { url, label }: { url: string; label: string } = $props();

	let pages = $state(0);
	let shown = $state(0);
	let error = $state<string | null>(null);
</script>

<div class="flex flex-col gap-2" data-testid="artifact-pdf" aria-label={label}>
	{#if error}
		<p role="alert" class="text-sm text-destructive">{error}</p>
	{:else if pages === 0}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{:else}
		<p class="text-xs text-muted-foreground">
			{shown < pages
				? t('artifacts.pdf.pagesLimited', { shown, count: pages })
				: t('artifacts.pdf.pages', { count: pages })}
		</p>
	{/if}
	<div
		class="flex flex-col items-center gap-3"
		{@attach (element: HTMLElement) => {
			const controller = new AbortController();
			error = null;
			pages = 0;
			fetchArtifactBytes(url)
				.then((data) =>
					renderPdf(element, data, controller.signal, (count, rendered) => {
						pages = count;
						shown = rendered;
					})
				)
				.catch((e: unknown) => {
					if (!controller.signal.aborted) error = e instanceof Error ? e.message : String(e);
				});
			return () => {
				controller.abort();
				element.replaceChildren();
			};
		}}
	></div>
</div>
