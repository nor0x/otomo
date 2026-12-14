<script lang="ts">
	import { onDestroy } from 'svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { getWorkspaceStatus, workspaceQueryKeys } from '#lib/api/workspace.ts';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import ConnectionIndicator from '#lib/components/common/connection-indicator.svelte';
	import { refreshAgentsOnEvents } from '#lib/components/agents/agent-events.ts';
	import AgentGrid from '#lib/components/overview/agent-grid.svelte';
	import InboxSummary from '#lib/components/overview/inbox-summary.svelte';
	import RunningNow from '#lib/components/overview/running-now.svelte';
	import UpcomingJobs from '#lib/components/overview/upcoming-jobs.svelte';
	import { LiveAgentStatus } from '#lib/components/overview/live-agents.svelte.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import type { PageProps } from './$types';

	// Workspace overview (spec 19 UI-12, spec 17 §7): a fixed layout until spec 20 makes it configurable (D18). One call
	// to the workspace status, kept live by `agent.status` (merged in place) and refetched on run, sandbox, agent,
	// input and job changes.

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

	<div class="grid gap-6 lg:grid-cols-[minmax(0,2fr)_minmax(0,1fr)]">
		<AgentGrid {agents} {runs} loading={status.isPending} />
		<div class="flex flex-col gap-6">
			<InboxSummary count={status.data?.pendingInputCount ?? 0} />
			<RunningNow {agents} {runs} />
			<UpcomingJobs jobs={status.data?.jobs.nextRuns ?? []} {agents} />
		</div>
	</div>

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
