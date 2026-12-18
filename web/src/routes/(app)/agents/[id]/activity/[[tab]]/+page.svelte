<script lang="ts">
	import { ChartColumn, History } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import { listAgentRuns, type RunSummary } from '#lib/api/trace.ts';
	import {
		formatTokens,
		formatUsd,
		getUsage,
		reportDays,
		stackByDay,
		totalOf,
		usageQueryKeys,
		type UsagePeriod,
		type UsageRow
	} from '#lib/api/usage.ts';
	import ColumnChart from '#lib/components/charts/column-chart.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import LogsView from '#lib/components/logs/logs-view.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import UsageTable from '#lib/components/usage/usage-table.svelte';
	import { shortDay } from '#lib/components/usage/format.ts';
	import { ago } from '#lib/i18n/format.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// An agent's Activity tab (spec 23 §7.3): its runs, its logs and its usage, built from the run list, the logs view
	// and the usage report filtered to the agent (`GET /api/usage?agentId=`).

	const tabs = ['runs', 'logs', 'usage'] as const;
	type Tab = (typeof tabs)[number];

	const agentId = $derived(page.params.id ?? '');
	const tab = $derived<Tab>(
		tabs.includes(page.params.tab as Tab) ? (page.params.tab as Tab) : 'runs'
	);

	// Runs: pages of 50, newest first.
	let pages = $state<RunSummary[][]>([]);
	let cursor = $state<string | null>(null);
	let loadingMore = $state(false);
	const first = createQuery(() => ({
		queryKey: ['runs', 'agent', agentId],
		queryFn: () => listAgentRuns(agentId),
		enabled: tab === 'runs'
	}));
	$effect(() => {
		if (first.data) {
			pages = [first.data.items];
			cursor = first.data.nextCursor;
		}
	});
	const runs = $derived(pages.flat());
	async function more() {
		if (!cursor) return;
		loadingMore = true;
		try {
			const next = await listAgentRuns(agentId, cursor);
			pages = [...pages, next.items];
			cursor = next.nextCursor;
		} finally {
			loadingMore = false;
		}
	}

	// Usage.
	const periods: UsagePeriod[] = ['7d', '30d', '90d'];
	let period = $state<UsagePeriod>('30d');
	const days = createQuery(() => ({
		queryKey: usageQueryKeys.report(period, 'day', null, agentId),
		queryFn: () => getUsage(period, 'day', null, Date.now(), agentId),
		enabled: tab === 'usage'
	}));
	const perDay = createQuery(() => ({
		queryKey: usageQueryKeys.report(period, 'day', 'model', agentId),
		queryFn: () => getUsage(period, 'day', 'model', Date.now(), agentId),
		enabled: tab === 'usage'
	}));
	const byModel = createQuery(() => ({
		queryKey: usageQueryKeys.report(period, 'model', null, agentId),
		queryFn: () => getUsage(period, 'model', null, Date.now(), agentId),
		enabled: tab === 'usage'
	}));
	const totals = $derived(days.data ? totalOf(days.data.rows) : null);
	const stacked = $derived.by(() => {
		const dayReport = days.data;
		const splitReport = perDay.data;
		return dayReport && splitReport
			? stackByDay(splitReport.rows, reportDays(dayReport), (r: UsageRow) => r.costUsd)
			: null;
	});

	const tabClass = (active: boolean) =>
		cn(
			'-mb-px border-b-2 px-3 py-1.5 text-sm',
			active
				? 'border-primary font-medium'
				: 'border-transparent text-muted-foreground hover:text-foreground'
		);
	const toggle = 'rounded-md px-2.5 py-1 text-sm';
	const toggleOn = 'bg-background shadow-xs font-medium';
</script>

<div class="mx-auto flex h-full max-w-6xl flex-col gap-4 p-4 sm:p-6" data-testid="agent-activity">
	<nav class="flex gap-1 border-b" aria-label={t('agentSpace.activity.tabs')}>
		{#each tabs as id (id)}
			<a
				href="/agents/{agentId}/activity/{id}"
				aria-current={tab === id ? 'page' : undefined}
				data-activity-tab={id}
				class={tabClass(tab === id)}
			>
				{t(`agentSpace.activity.${id}`)}
			</a>
		{/each}
	</nav>

	{#if tab === 'runs'}
		{#if first.isError}
			<p role="alert" class="text-sm text-destructive">{first.error?.message}</p>
		{:else if first.isSuccess && runs.length === 0}
			<EmptyState icon={History} title={t('agentSpace.runs.empty')} />
		{:else}
			<Card class="overflow-x-auto p-0">
				<table class="w-full text-sm" data-testid="agent-runs">
					<thead class="bg-muted text-left text-xs text-muted-foreground">
						<tr>
							<th class="px-3 py-2 font-medium">{t('agentSpace.runs.started')}</th>
							<th class="px-3 py-2 font-medium">{t('agentSpace.runs.status')}</th>
							<th class="px-3 py-2 font-medium">{t('agentSpace.runs.origin')}</th>
							<th class="px-3 py-2 text-right font-medium">{t('agentSpace.runs.steps')}</th>
							<th class="px-3 py-2 text-right font-medium">{t('agentSpace.runs.tokens')}</th>
							<th class="px-3 py-2 text-right font-medium">{t('agentSpace.runs.cost')}</th>
						</tr>
					</thead>
					<tbody>
						{#each runs as run (run.id)}
							<tr class="border-t" data-testid="agent-run" data-status={run.status}>
								<td class="px-3 py-1.5 whitespace-nowrap">
									<a href="/runs/{run.id}" class="underline-offset-2 hover:underline">
										{ago(run.createdAt)}
									</a>
								</td>
								<td class="px-3 py-1.5">{t(`trace.status.${run.status}`)}</td>
								<td class="px-3 py-1.5">{t(`agentSpace.origin.${run.origin}`)}</td>
								<td class="px-3 py-1.5 text-right tabular-nums">{run.stepCount}</td>
								<td class="px-3 py-1.5 text-right tabular-nums">
									{formatTokens(run.inputTokens + run.outputTokens)}
								</td>
								<td class="px-3 py-1.5 text-right tabular-nums">
									{formatUsd(run.costMicroUsd / 1_000_000)}
								</td>
							</tr>
						{/each}
					</tbody>
				</table>
			</Card>
			{#if cursor}
				<Button variant="outline" class="self-center" disabled={loadingMore} onclick={more}>
					{t('agentSpace.runs.more')}
				</Button>
			{/if}
		{/if}
	{:else if tab === 'logs'}
		<div class="min-h-96 flex-1">
			{#key agentId}
				<LogsView {agentId} />
			{/key}
		</div>
	{:else}
		<div class="flex flex-wrap items-center justify-between gap-2">
			<p class="text-sm text-muted-foreground" data-testid="agent-usage-total">
				{#if totals}
					{t('agentSpace.usage.total', {
						cost: formatUsd(totals.costUsd),
						input: formatTokens(totals.inputTokens),
						output: formatTokens(totals.outputTokens),
						calls: totals.calls
					})}
				{/if}
			</p>
			<div class="flex rounded-lg bg-muted p-0.5" role="group" aria-label={t('usage.period')}>
				{#each periods as p (p)}
					<button
						type="button"
						class={cn(toggle, period === p && toggleOn)}
						aria-pressed={period === p}
						onclick={() => (period = p)}
					>
						{t(`usage.periods.${p}` as MessageKey)}
					</button>
				{/each}
			</div>
		</div>
		<Card class="flex flex-col gap-3 p-4">
			<h2 class="font-medium">{t('usage.chart.costPerDay')}</h2>
			{#if !stacked}
				<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
			{:else if stacked.max === 0}
				<EmptyState icon={ChartColumn} title={t('usage.empty')} />
			{:else}
				<ColumnChart
					days={stacked.days}
					series={stacked.series}
					seriesName={(key: string) => stacked.labels[key] || key}
					format={formatUsd}
					dayLabel={shortDay}
					label={t('usage.chart.costPerDay')}
					height={200}
				/>
			{/if}
		</Card>
		<UsageTable
			title={t('usage.byModel')}
			nameHeader={t('usage.model')}
			query={byModel}
			fallbackName={(key: string) => key}
			testid="agent-usage-models"
		/>
	{/if}
</div>
