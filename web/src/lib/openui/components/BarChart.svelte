<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import ChartView from './ChartView.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { barSpec, seriesRows } from '../charts.ts';

	let { props }: ComponentRenderProps<PropsOf<'BarChart'>> = $props();

	const series = $derived(props.series.map((s) => s.props));
	const spec = $derived(barSpec(props.labels, series, props.stacked, props.horizontal));
	const rows = $derived(seriesRows(props.labels, series));
</script>

<div data-ou="BarChart"><ChartView {spec} label={t('openui.chart')} {rows} /></div>
