<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import ChartView from './ChartView.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { lineSpec, seriesRows } from '../charts.ts';

	let { props }: ComponentRenderProps<PropsOf<'LineChart'>> = $props();

	const series = $derived(props.series.map((s) => s.props));
	const spec = $derived(lineSpec(props.labels, series, props.area));
	const rows = $derived(seriesRows(props.labels, series));
</script>

<div data-ou="LineChart"><ChartView {spec} label={t('openui.chart')} {rows} /></div>
