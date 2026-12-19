<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import ChartView from './ChartView.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { pieSpec } from '../charts.ts';

	let { props }: ComponentRenderProps<PropsOf<'PieChart'>> = $props();

	const spec = $derived(pieSpec(props.labels, props.values, props.donut));
	const rows = $derived(props.labels.map((label, i) => ({ label, value: props.values[i] })));
</script>

<div data-ou="PieChart"><ChartView {spec} label={t('openui.chart')} {rows} /></div>
