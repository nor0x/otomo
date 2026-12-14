<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import Card from '#lib/components/ui/card.svelte';
	import ColumnChart from '#lib/components/charts/column-chart.svelte';
	import {
		formatTokens,
		formatUsd,
		getUsage,
		reportDays,
		stackByDay,
		totalOf,
		usageQueryKeys
	} from '#lib/api/usage.ts';
	import type { UsageRange } from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { shortDay } from '#lib/components/usage/format.ts';
	import WidgetSection from './widget-section.svelte';

	// Usage over a range (spec 20 §4.1, spec 18 OB-05): cost as the headline, tokens and calls below, and the cost per
	// local day for the 7- and 30-day ranges. Refreshed every minute while the dashboard is open.

	let { title, range = '7d' }: { title?: string; range?: UsageRange } = $props();

	const usage = createQuery(() => ({
		queryKey: usageQueryKeys.report(range, 'day', null),
		queryFn: () => getUsage(range, 'day'),
		refetchInterval: 60_000
	}));
	const total = $derived(usage.data ? totalOf(usage.data.rows) : null);
	const chart = $derived(
		usage.data && range !== '24h'
			? stackByDay(usage.data.rows, reportDays(usage.data), (r) => r.costUsd)
			: null
	);
</script>

<WidgetSection title={title || t('layout.widget.usage')} href="/usage">
	<Card class="flex flex-1 flex-col gap-3 p-4" data-testid="usage-widget" data-range={range}>
		<div class="flex flex-col gap-0.5">
			<span class="text-xs text-muted-foreground">{t(`layout.usage.range.${range}`)}</span>
			{#if usage.isError}
				<p role="alert" class="text-sm text-destructive">{usage.error?.message}</p>
			{:else if total}
				<span class="text-2xl font-semibold tabular-nums" data-testid="usage-widget-cost">
					{formatUsd(total.costUsd)}
				</span>
				<span class="text-xs text-muted-foreground tabular-nums" data-testid="usage-widget-tokens">
					{t('usage.tokensInOut', {
						input: formatTokens(total.inputTokens),
						output: formatTokens(total.outputTokens)
					})} · {t('usage.calls', { count: total.calls })}
				</span>
			{:else}
				<span class="text-sm text-muted-foreground">{t('common.loading')}</span>
			{/if}
		</div>
		{#if chart && chart.max > 0}
			<ColumnChart
				days={chart.days}
				series={chart.series}
				seriesName={() => t('usage.cost')}
				format={formatUsd}
				dayLabel={shortDay}
				label={t('usage.chart.costPerDay')}
				compact
				height={64}
			/>
		{/if}
	</Card>
</WidgetSection>
