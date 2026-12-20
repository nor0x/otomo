<script lang="ts">
	import Card from '#lib/components/ui/card.svelte';
	import { formatTokens, formatUsd, type UsageReport } from '#lib/api/usage.ts';
	import type { AgentSummary } from '#lib/api/agents.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { t } from '#lib/i18n/t.ts';

	// A usage table (spec 18 §7: top agents, per model): rows by cost, largest first. With `agents`, rows keyed by an
	// agent show its face and link to its usage (spec 23 §6.8).

	let {
		title,
		nameHeader,
		query,
		fallbackName,
		testid,
		agents
	}: {
		title: string;
		nameHeader: string;
		query: { data?: UsageReport; isError: boolean; error: Error | null };
		fallbackName: (key: string) => string;
		testid: string;
		agents?: readonly AgentSummary[];
	} = $props();

	const agentOf = $derived(new Map((agents ?? []).map((a) => [a.id, a])));

	const rows = $derived(
		[...(query.data?.rows ?? [])].sort(
			(a, b) => b.costUsd + b.valueUsd - (a.costUsd + a.valueUsd) || b.calls - a.calls
		)
	);
	// Subscription accounts (spec 28 §6.9): their value at API prices, beside what was spent.
	const showValue = $derived(rows.some((r) => r.valueUsd > 0));
</script>

<Card class="flex flex-col gap-3 p-4" data-testid={testid}>
	<h2 class="font-medium">{title}</h2>
	{#if query.isError}
		<p role="alert" class="text-sm text-destructive">{query.error?.message}</p>
	{:else if !query.data}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{:else if rows.length === 0}
		<p class="text-sm text-muted-foreground">{t('usage.empty')}</p>
	{:else}
		<div class="overflow-x-auto">
			<table class="w-full text-sm">
				<thead class="text-left text-xs text-muted-foreground">
					<tr>
						<th class="py-1.5 pr-3 font-medium">{nameHeader}</th>
						<th class="px-3 py-1.5 text-right font-medium">{t('usage.callsHeader')}</th>
						<th class="px-3 py-1.5 text-right font-medium">{t('usage.tokensIn')}</th>
						<th class="px-3 py-1.5 text-right font-medium">{t('usage.tokensOut')}</th>
						<th class="py-1.5 pl-3 text-right font-medium">{t('usage.cost')}</th>
						{#if showValue}
							<th class="py-1.5 pl-3 text-right font-medium" title={t('usage.valueHelp')}>
								{t('usage.value')}
							</th>
						{/if}
					</tr>
				</thead>
				<tbody>
					{#each rows as row (row.key)}
						{@const agent = agentOf.get(row.key)}
						<tr class="border-t" data-testid="usage-row">
							<td class="max-w-48 truncate py-1.5 pr-3" title={row.label ?? row.key}>
								{#if agent}
									<a
										href="?agent={agent.id}"
										class="inline-flex items-center gap-1.5 hover:underline"
									>
										<AgentAvatar
											seed={agent.appearance.avatarSeed}
											agentId={agent.id}
											size={18}
											mode="static"
										/>
										{row.label || agent.name}
									</a>
								{:else}
									{row.label || fallbackName(row.key)}
								{/if}
							</td>
							<td class="px-3 py-1.5 text-right tabular-nums">{row.calls}</td>
							<td class="px-3 py-1.5 text-right tabular-nums">{formatTokens(row.inputTokens)}</td>
							<td class="px-3 py-1.5 text-right tabular-nums">{formatTokens(row.outputTokens)}</td>
							<td class="py-1.5 pl-3 text-right font-medium tabular-nums">
								{formatUsd(row.costUsd)}
							</td>
							{#if showValue}
								<td class="py-1.5 pl-3 text-right text-muted-foreground tabular-nums">
									{formatUsd(row.valueUsd)}
								</td>
							{/if}
						</tr>
					{/each}
				</tbody>
			</table>
		</div>
	{/if}
</Card>
