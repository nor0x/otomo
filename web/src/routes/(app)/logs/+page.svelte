<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import LogsView from '#lib/components/logs/logs-view.svelte';
	import { listAgents, queryKeys as agentQueryKeys } from '#lib/api/agents.ts';
	import AgentFilterControl from '#lib/components/library/agent-filter-control.svelte';
	import { useAgentFilter } from '#lib/components/library/agent-filter.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	// The global logs page (spec 18 §7); `?runId=`, `?sandboxId=` and `?agentId=` preset the filters. A Library page
	// (spec 23 §7.7): `?agent=` keeps one agent's logs, shown as a removable chip.

	const agents = createQuery(() => ({
		queryKey: agentQueryKeys.agents(false),
		queryFn: () => listAgents()
	}));
	const agentNames = $derived(new Map((agents.data ?? []).map((a) => [a.id, a.name])));
	const filter = useAgentFilter();
	const agentId = $derived(filter.id || page.url.searchParams.get('agentId') || undefined);
	let runId = $state(page.url.searchParams.get('runId') ?? undefined);
	let sandboxId = $state(page.url.searchParams.get('sandboxId') ?? undefined);
</script>

<PageHeader title={t('nav.logs')} library>
	{#snippet actions()}
		<AgentFilterControl agents={agents.data} value={agentId ?? ''} onchange={filter.set} />
	{/snippet}
</PageHeader>

<div class="flex h-[calc(100dvh-8rem)] min-h-96 flex-col p-4 sm:p-6 lg:h-[calc(100dvh-4rem)]">
	{#key agentId}
		<LogsView {agentId} bind:runId bind:sandboxId {agentNames} />
	{/key}
</div>
