<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import ChartView from './ChartView.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { scatterSpec } from '../charts.ts';

	let { props }: ComponentRenderProps<PropsOf<'ScatterChart'>> = $props();

	const spec = $derived(scatterSpec(props.points, props.xLabel, props.yLabel));
</script>

<div data-ou="ScatterChart"><ChartView {spec} label={t('openui.chart')} rows={props.points} /></div>
