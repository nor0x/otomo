<script lang="ts">
	import { onDestroy } from 'svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { getWorkspaceStatus, workspaceQueryKeys } from '#lib/api/workspace.ts';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import ConnectionIndicator from '#lib/components/common/connection-indicator.svelte';
	import { refreshAgentsOnEvents } from '#lib/components/agents/agent-events.ts';
	import HomeDashboard from '#lib/components/home/home-dashboard.svelte';
	import AgentGrid from '#lib/components/overview/agent-grid.svelte';
	import { layout } from '#lib/state/layout.svelte.ts';
	import { LiveAgentStatus } from '#lib/components/overview/live-agents.svelte.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import type { PageProps } from './$types';

	// Workspace overview (spec 19 UI-12, spec 17 §7): the user's dashboard of widgets (spec 20 §4.1, D18). One call to
	// the workspace status feeds the status widgets, kept live by `agent.status` (merged in place) and refetched on run,
	// sandbox, agent, input and job changes.

	let { data }: PageProps = $props();
	const hub = useHub();
	const queryClient = useQueryClient();
	refreshAgentsOnEvents(queryClient);

	const status = createQuery(() => ({
		queryKey: workspaceQueryKeys.status,
		queryFn: getWorkspaceStatus,
		placeholderData: (previous) => previous
	}));

	const live = new LiveAgentStatus(hub);
	const agents = $derived(live.merge(status.data?.agents ?? []));
	const runs = $derived(status.data?.runningRuns ?? []);

	const refetch = () => void queryClient.invalidateQueries({ queryKey: workspaceQueryKeys.status });
	const offs = [
		...[
			'run.status',
			'sandbox.status',
			'agent.updated',
			'inputRequest.created',
			'inputRequest.resolved',
			'job.run'
		].map((type) => hub.on(type, refetch)),
		hub.onResynced(() => {
			live.updates = {};
			refetch();
		})
	];
	onDestroy(() => {
		live.dispose();
		offs.forEach((off) => off());
	});

	const engine = $derived(status.data?.sandboxEngine);
</script>

<PageHeader title={t('overview.title')} />

<div class="mx-auto flex max-w-6xl flex-col gap-6 p-4 sm:p-6">
	<div class="flex flex-col gap-1">
		<h2 class="text-lg font-semibold" data-testid="greeting">
			{t('overview.greeting', { name: data.me?.displayName ?? '' })}
		</h2>
		<p class="text-sm text-muted-foreground">{t('overview.intro')}</p>
	</div>

	<!-- The agents (the room of spec 23 §7.2 replaces this grid, AF-07), then the board when it is on. -->
	<AgentGrid {agents} {runs} loading={status.isPending} />
	{#if layout.room.board}
		<HomeDashboard {agents} {runs} status={status.data} />
	{/if}

	<div class="flex flex-wrap items-center justify-between gap-2 px-1 text-xs text-muted-foreground">
		<span class="flex flex-wrap gap-x-3">
			<span data-testid="server-version">
				{t('overview.server', {
					version: data.meta?.serverVersion ?? '',
					mode: data.meta?.mode ?? ''
				})}
			</span>
			{#if engine}
				<span data-testid="sandbox-engine" data-status={engine.status}>
					{t('overview.engine', { provider: engine.provider, status: engine.status })}
				</span>
			{/if}
		</span>
		<ConnectionIndicator status={hub.status} />
	</div>
</div>
