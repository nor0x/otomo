<script lang="ts">
	import type { ComponentRenderProps } from '@openuidev/svelte-lang';
	import type { PropsOf } from '../library/schema.ts';
	import ChartView from './ChartView.svelte';
	import { t } from '#lib/i18n/t.ts';

	let { props }: ComponentRenderProps<PropsOf<'VegaLite'>> = $props();
</script>

<div data-ou="VegaLite"><ChartView spec={props.spec} label={t('openui.chart')} /></div>
