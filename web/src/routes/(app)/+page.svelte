<script lang="ts">
	import { onDestroy } from 'svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import ConnectionIndicator from '#lib/components/common/connection-indicator.svelte';
	import { refreshAgentsOnEvents } from '#lib/components/agents/agent-events.ts';
	import AgentGrid from '#lib/components/overview/agent-grid.svelte';
	import RunningNow from '#lib/components/overview/running-now.svelte';
	import { LiveAgentStatus } from '#lib/components/overview/live-agents.svelte.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import type { PageProps } from './$types';

	// Workspace overview (spec 19 UI-12): a fixed layout until spec 20 makes it configurable (D18).

	let { data }: PageProps = $props();
	const hub = useHub();
	const queryClient = useQueryClient();
	refreshAgentsOnEvents(queryClient);

	const agentsQuery = createQuery(() => ({
		queryKey: queryKeys.agents(false),
		queryFn: () => listAgents(false)
	}));

	const live = new LiveAgentStatus(hub);
	const agents = $derived(live.merge(agentsQuery.data ?? []));

	// "Running now" refetches when any run changes state; a reconnect refetches everything.
	let runVersion = $state(0);
	const offs = [
		hub.on('run.status', () => runVersion++),
		hub.onResynced(() => {
			live.updates = {};
			runVersion++;
			void queryClient.invalidateQueries({ queryKey: ['agents'] });
		})
	];
	onDestroy(() => {
		live.dispose();
		offs.forEach((off) => off());
	});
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
		<AgentGrid {agents} loading={agentsQuery.isPending} />
		<RunningNow {agents} version={runVersion} />
	</div>

	<div class="flex flex-wrap items-center justify-between gap-2 px-1 text-xs text-muted-foreground">
		<span data-testid="server-version">
			{t('overview.server', {
				version: data.meta?.serverVersion ?? '',
				mode: data.meta?.mode ?? ''
			})}
		</span>
		<ConnectionIndicator status={hub.status} />
	</div>
</div>
