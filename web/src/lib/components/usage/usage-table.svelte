<script lang="ts">
	import Card from '#lib/components/ui/card.svelte';
	import { formatTokens, formatUsd, type UsageReport } from '#lib/api/usage.ts';
	import { t } from '#lib/i18n/t.ts';

	// A usage table (spec 18 §7: top agents, per model): rows by cost, largest first.

	let {
		title,
		nameHeader,
		query,
		fallbackName,
		testid
	}: {
		title: string;
		nameHeader: string;
		query: { data?: UsageReport; isError: boolean; error: Error | null };
		fallbackName: (key: string) => string;
		testid: string;
	} = $props();

	const rows = $derived(
		[...(query.data?.rows ?? [])].sort((a, b) => b.costUsd - a.costUsd || b.calls - a.calls)
	);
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
					</tr>
				</thead>
				<tbody>
					{#each rows as row (row.key)}
						<tr class="border-t" data-testid="usage-row">
							<td class="max-w-48 truncate py-1.5 pr-3" title={row.label ?? row.key}>
								{row.label || fallbackName(row.key)}
							</td>
							<td class="px-3 py-1.5 text-right tabular-nums">{row.calls}</td>
							<td class="px-3 py-1.5 text-right tabular-nums">{formatTokens(row.inputTokens)}</td>
							<td class="px-3 py-1.5 text-right tabular-nums">{formatTokens(row.outputTokens)}</td>
							<td class="py-1.5 pl-3 text-right font-medium tabular-nums">
								{formatUsd(row.costUsd)}
							</td>
						</tr>
					{/each}
				</tbody>
			</table>
		</div>
	{/if}
</Card>
