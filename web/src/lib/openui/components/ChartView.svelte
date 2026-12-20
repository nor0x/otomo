<script lang="ts">
	import { mode } from 'mode-watcher';
	import { renderChart } from '#lib/artifacts/chart.ts';
	import { t } from '#lib/i18n/t.ts';
	import { asText } from '../format.ts';
	import { getOpenUiHost } from '../host.ts';

	// One chart of a program: vega-embed (lazy) with an inline-only loader, or in an artifact the Chart renderer's
	// loader for its own files (spec 27 §4.3). `rows` is the data again as a table for screen readers (§7).

	let {
		spec,
		label,
		rows = []
	}: { spec: Record<string, unknown>; label: string; rows?: Record<string, unknown>[] } = $props();

	const host = getOpenUiHost();
	const dark = $derived(mode.current === 'dark');
	const columns = $derived(rows.length ? Object.keys(rows[0]) : []);
</script>

<figure class="min-w-0" aria-label={label}>
	{#key `${dark}:${JSON.stringify(spec)}`}
		<div
			class="w-full"
			data-testid="openui-chart"
			{@attach (element: HTMLElement) => {
				let dispose: (() => void) | undefined;
				let gone = false;
				element.dataset.state = 'loading';
				const source = host.artifact ? { ...host.artifact, path: 'index.oui' } : null;
				renderChart(element, spec, source, dark)
					.then((free) => {
						if (gone) free();
						else {
							dispose = free;
							element.dataset.state = 'ready';
						}
					})
					.catch(() => {
						element.dataset.state = 'error';
						element.textContent = t('openui.chartFailed');
					});
				return () => {
					gone = true;
					dispose?.();
				};
			}}
		></div>
	{/key}
	{#if rows.length}
		<details class="mt-1 text-xs text-muted-foreground">
			<summary class="cursor-pointer">{t('openui.chartData')}</summary>
			<table class="mt-1 w-full text-left">
				<thead>
					<tr>
						{#each columns as c (c)}<th class="pr-3 font-medium">{c}</th>{/each}
					</tr>
				</thead>
				<tbody>
					{#each rows as row, i (i)}
						<tr>
							{#each columns as c (c)}<td class="pr-3">{asText(row[c])}</td>{/each}
						</tr>
					{/each}
				</tbody>
			</table>
		</details>
	{/if}
</figure>
