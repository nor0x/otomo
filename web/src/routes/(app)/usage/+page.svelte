<script lang="ts">
	import { ChartColumn, Table } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import ColumnChart from '#lib/components/charts/column-chart.svelte';
	import UsageTable from '#lib/components/usage/usage-table.svelte';
	import {
		formatTokens,
		formatUsd,
		getUsage,
		getUsageSummary,
		noAgentKey,
		totalOf,
		otherSeries,
		reportDays,
		stackByDay,
		usageQueryKeys,
		type UsagePeriod,
		type UsageRow,
		type UsageTotals
	} from '#lib/api/usage.ts';
	import { shortDay } from '#lib/components/usage/format.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import { listAgents, queryKeys as agentQueryKeys } from '#lib/api/agents.ts';
	import AgentFilterControl from '#lib/components/library/agent-filter-control.svelte';
	import { useAgentFilter } from '#lib/components/library/agent-filter.svelte.ts';

	// The usage page (spec 18 §7): totals for today, 7 and 30 days; cost or tokens per local day, stacked by agent or
	// model (dataviz conventions: fixed series order, "Other" past six, legend, table view); agents and models tables.

	const periods: UsagePeriod[] = ['7d', '30d', '90d'];
	type Measure = 'cost' | 'value' | 'tokens';
	type Split = 'agent' | 'model' | 'source';

	let period = $state<UsagePeriod>('30d');
	let measure = $state<Measure>('cost');
	let chosenSplit = $state<Split>('agent');
	// A Library page (spec 23 §7.7): `?agent=` keeps one agent's usage, stacked by model.
	const filter = useAgentFilter();
	const agentId = $derived(filter.id || null);
	const split = $derived<Split>(agentId ? 'model' : chosenSplit);
	const agents = createQuery(() => ({
		queryKey: agentQueryKeys.agents(false),
		queryFn: () => listAgents()
	}));
	let tableView = $state(false);

	const summary = createQuery(() => ({
		queryKey: usageQueryKeys.summary,
		queryFn: getUsageSummary,
		refetchInterval: 60_000
	}));
	const days = createQuery(() => ({
		queryKey: usageQueryKeys.report(period, 'day', null, agentId),
		queryFn: () => getUsage(period, 'day', null, Date.now(), agentId)
	}));
	const perDay = createQuery(() => ({
		queryKey: usageQueryKeys.report(period, 'day', split, agentId),
		queryFn: () => getUsage(period, 'day', split, Date.now(), agentId)
	}));
	const byAgent = createQuery(() => ({
		queryKey: usageQueryKeys.report(period, 'agent', null),
		queryFn: () => getUsage(period, 'agent'),
		enabled: !agentId
	}));
	const byModel = createQuery(() => ({
		queryKey: usageQueryKeys.report(period, 'model', null, agentId),
		queryFn: () => getUsage(period, 'model', null, Date.now(), agentId)
	}));
	const bySource = createQuery(() => ({
		queryKey: usageQueryKeys.report(period, 'source', null, agentId),
		queryFn: () => getUsage(period, 'source', null, Date.now(), agentId)
	}));
	const agentTotals = $derived(days.data ? totalOf(days.data.rows) : null);

	// `value`: subscription CLI accounts' usage at API prices (spec 28 §6.9), which costs nothing extra.
	const valueOf = (r: UsageRow) =>
		measure === 'cost'
			? r.costUsd
			: measure === 'value'
				? r.valueUsd
				: r.inputTokens + r.outputTokens;
	const format = (v: number) => (measure === 'tokens' ? formatTokens(v) : formatUsd(v));
	// Both results are read on every run, before either is checked: TanStack Query reports changes only of the
	// properties read, so with `a && b` a `b` that arrives before `a` would never show.
	const stacked = $derived.by(() => {
		const dayReport = days.data;
		const splitReport = perDay.data;
		return dayReport && splitReport
			? stackByDay(splitReport.rows, reportDays(dayReport), valueOf)
			: null;
	});

	function seriesName(key: string): string {
		if (key === otherSeries) return t('usage.other');
		if (key === noAgentKey) return split === 'source' ? t('usage.noSource') : t('usage.noAgent');
		return stacked?.labels[key] || key;
	}

	const tiles = $derived<{ label: MessageKey; totals: UsageTotals | undefined }[]>([
		{ label: 'usage.today', totals: summary.data?.today },
		{ label: 'layout.usage.range.7d', totals: summary.data?.last7Days },
		{ label: 'layout.usage.range.30d', totals: summary.data?.last30Days }
	]);

	const toggle = 'rounded-md px-2.5 py-1 text-sm';
	const toggleOn = 'bg-background shadow-xs font-medium';
</script>

<PageHeader title={t('nav.usage')} library>
	{#snippet actions()}
		<AgentFilterControl agents={agents.data} value={agentId ?? ''} onchange={filter.set} />
		<div class="flex rounded-lg bg-muted p-0.5" role="group" aria-label={t('usage.period')}>
			{#each periods as p (p)}
				<button
					type="button"
					class={cn(toggle, period === p && toggleOn)}
					aria-pressed={period === p}
					onclick={() => (period = p)}
					data-testid="usage-period-{p}"
				>
					{t(`usage.periods.${p}` as MessageKey)}
				</button>
			{/each}
		</div>
	{/snippet}
</PageHeader>

<div class="mx-auto flex max-w-6xl flex-col gap-4 p-4 sm:p-6" data-testid="usage-page">
	{#if agentId}
		<p class="text-sm text-muted-foreground" data-testid="usage-agent-total">
			{#if agentTotals}
				{t('agentSpace.usage.total', {
					cost: formatUsd(agentTotals.costUsd),
					input: formatTokens(agentTotals.inputTokens),
					output: formatTokens(agentTotals.outputTokens),
					calls: agentTotals.calls
				})}
			{/if}
		</p>
	{:else}
		<dl class="grid grid-cols-1 gap-3 sm:grid-cols-3">
			{#each tiles as tile (tile.label)}
				<Card class="flex flex-col gap-0.5 p-4">
					<dt class="text-xs text-muted-foreground">{t(tile.label)}</dt>
					<dd class="text-2xl font-semibold tabular-nums" data-testid="usage-tile-cost">
						{tile.totals ? formatUsd(tile.totals.costUsd) : '…'}
					</dd>
					{#if tile.totals}
						<dd class="text-xs text-muted-foreground tabular-nums">
							{t('usage.tokensInOut', {
								input: formatTokens(tile.totals.inputTokens),
								output: formatTokens(tile.totals.outputTokens)
							})} · {t('usage.calls', { count: tile.totals.calls })}
						</dd>
					{/if}
				</Card>
			{/each}
		</dl>
	{/if}

	<Card class="flex flex-col gap-3 p-4">
		<div class="flex flex-wrap items-center justify-between gap-2">
			<h2 class="font-medium">
				{t(
					measure === 'cost'
						? 'usage.chart.costPerDay'
						: measure === 'value'
							? 'usage.chart.valuePerDay'
							: 'usage.chart.tokensPerDay'
				)}
			</h2>
			<div class="flex flex-wrap items-center gap-2">
				<div class="flex rounded-lg bg-muted p-0.5" role="group" aria-label={t('usage.measure')}>
					{#each ['cost', 'value', 'tokens'] as const as m (m)}
						<button
							type="button"
							class={cn(toggle, measure === m && toggleOn)}
							aria-pressed={measure === m}
							onclick={() => (measure = m)}
							data-testid="usage-measure-{m}"
						>
							{t(`usage.measures.${m}`)}
						</button>
					{/each}
				</div>
				{#if !agentId}
					<div class="flex rounded-lg bg-muted p-0.5" role="group" aria-label={t('usage.stackBy')}>
						{#each ['agent', 'model', 'source'] as const as s (s)}
							<button
								type="button"
								class={cn(toggle, split === s && toggleOn)}
								aria-pressed={split === s}
								onclick={() => (chosenSplit = s)}
								data-testid="usage-split-{s}"
							>
								{t(`usage.splits.${s}`)}
							</button>
						{/each}
					</div>
				{/if}
				<Button
					variant="ghost"
					size="icon"
					aria-pressed={tableView}
					aria-label={tableView ? t('usage.showChart') : t('usage.showTable')}
					title={tableView ? t('usage.showChart') : t('usage.showTable')}
					onclick={() => (tableView = !tableView)}
					data-testid="usage-table-toggle"
				>
					{#if tableView}<ChartColumn />{:else}<Table />{/if}
				</Button>
			</div>
		</div>
		{#if days.isError || perDay.isError}
			<p role="alert" class="text-sm text-destructive">
				{(days.error ?? perDay.error)?.message}
			</p>
		{:else if !stacked}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{:else if stacked.max === 0}
			<EmptyState icon={ChartColumn} title={t('usage.empty')} />
		{:else if tableView}
			<div class="max-h-96 overflow-auto rounded-md border" data-testid="usage-day-table">
				<table class="w-full text-sm">
					<thead class="sticky top-0 bg-muted text-left text-xs text-muted-foreground">
						<tr>
							<th class="px-3 py-2 font-medium">{t('usage.day')}</th>
							{#each stacked.series as s (s)}
								<th class="px-3 py-2 text-right font-medium">{seriesName(s)}</th>
							{/each}
							<th class="px-3 py-2 text-right font-medium">{t('usage.total')}</th>
						</tr>
					</thead>
					<tbody>
						{#each stacked.days as day (day.day)}
							<tr class="border-t">
								<td class="px-3 py-1.5 whitespace-nowrap">{shortDay(day.day)}</td>
								{#each stacked.series as s (s)}
									<td class="px-3 py-1.5 text-right tabular-nums">
										{format(day.segments.find((x) => x.series === s)?.value ?? 0)}
									</td>
								{/each}
								<td class="px-3 py-1.5 text-right font-medium tabular-nums">{format(day.total)}</td>
							</tr>
						{/each}
					</tbody>
				</table>
			</div>
		{:else}
			<ColumnChart
				days={stacked.days}
				series={stacked.series}
				{seriesName}
				{format}
				dayLabel={shortDay}
				nameSingle
				label={t(
					measure === 'cost'
						? 'usage.chart.costPerDay'
						: measure === 'value'
							? 'usage.chart.valuePerDay'
							: 'usage.chart.tokensPerDay'
				)}
				height={220}
			/>
		{/if}
	</Card>

	<div class="grid gap-4 lg:grid-cols-2">
		{#if !agentId}
			<UsageTable
				title={t('usage.topAgents')}
				nameHeader={t('usage.agent')}
				query={byAgent}
				fallbackName={(key: string) => (key === noAgentKey ? t('usage.noAgent') : key)}
				testid="usage-agents"
				agents={agents.data}
			/>
		{/if}
		<UsageTable
			title={t('usage.byModel')}
			nameHeader={t('usage.model')}
			query={byModel}
			fallbackName={(key: string) => key}
			testid="usage-models"
		/>
		<UsageTable
			title={t('usage.bySource')}
			nameHeader={t('usage.source')}
			query={bySource}
			fallbackName={(key: string) => (key === noAgentKey ? t('usage.noSource') : key)}
			testid="usage-sources"
		/>
	</div>
</div>
