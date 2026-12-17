<script lang="ts">
	import { onDestroy } from 'svelte';
	import { LayoutGrid, Plus } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { inputQueryKeys, listInputRequests } from '#lib/api/inputs.ts';
	import { getWorkspaceStatus, workspaceQueryKeys } from '#lib/api/workspace.ts';
	import ConnectionIndicator from '#lib/components/common/connection-indicator.svelte';
	import { refreshAgentsOnEvents } from '#lib/components/agents/agent-events.ts';
	import HomeDashboard from '#lib/components/home/home-dashboard.svelte';
	import Room from '#lib/components/room/room.svelte';
	import { partOfDay } from '#lib/components/room/room.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { layout, railOrder } from '#lib/state/layout.svelte.ts';
	import { LiveAgentStatus } from '#lib/components/overview/live-agents.svelte.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import type { PageProps } from './$types';

	// The room (spec 23 §7.2, D63): the agents grouped by what they need from the user, the crew composer, and the
	// board of widgets below it (spec 20 §4.1). One call to the workspace status feeds both, kept live by `agent.status`
	// (merged in place) and refetched on run, sandbox, agent, input and job changes; the pending input requests feed
	// "Needs you".

	let { data }: PageProps = $props();
	const hub = useHub();
	const queryClient = useQueryClient();
	refreshAgentsOnEvents(queryClient);

	const status = createQuery(() => ({
		queryKey: workspaceQueryKeys.status,
		queryFn: getWorkspaceStatus,
		placeholderData: (previous) => previous
	}));

	const pendingRequests = createQuery(() => ({
		queryKey: inputQueryKeys.list('Pending'),
		queryFn: () => listInputRequests({ status: 'Pending', limit: 100 }),
		placeholderData: (previous) => previous
	}));

	const live = new LiveAgentStatus(hub);
	const agents = $derived(live.merge(status.data?.agents ?? []));
	const roomAgents = $derived(
		railOrder(
			agents.filter((agent) => !agent.archivedAt),
			layout.railAgentIds
		)
	);
	const runs = $derived(status.data?.runningRuns ?? []);

	const refetch = () => {
		void queryClient.invalidateQueries({ queryKey: workspaceQueryKeys.status });
		void queryClient.invalidateQueries({ queryKey: inputQueryKeys.list('Pending') });
	};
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
	const greeting = $derived(
		t(`room.greeting.${partOfDay(new Date().getHours())}`, { name: data.me?.displayName ?? '' })
	);

	let board = $state<{ edit: () => void }>();
	let arranging = $state(false);

	function arrange() {
		arranging = !arranging;
		if (arranging && layout.room.board) board?.edit();
	}
</script>

<svelte:head><title>{t('nav.room')} · otomo</title></svelte:head>

<div class="mx-auto flex max-w-6xl flex-col gap-8 p-4 sm:p-6">
	<header class="flex flex-wrap items-center justify-between gap-3">
		<h1 class="text-xl font-semibold" data-testid="greeting">{greeting}</h1>
		<div class="flex items-center gap-2">
			<Button
				variant="ghost"
				size="sm"
				aria-pressed={arranging}
				data-testid="room-arrange"
				onclick={arrange}
			>
				<LayoutGrid />{t('room.arrange')}
			</Button>
			<Button href="/agents/new" variant="outline" size="sm"><Plus />{t('rail.newAgent')}</Button>
		</div>
	</header>

	{#if arranging}
		<div
			class="flex flex-wrap gap-x-6 gap-y-2 rounded-lg border bg-surface p-3 text-sm"
			data-testid="room-options"
		>
			<label class="flex items-center gap-2">
				<input
					type="checkbox"
					checked={layout.room.showResting}
					onchange={(event) => {
						const showResting = event.currentTarget.checked;
						void layout.changeRoom((room) => ({ ...room, showResting })).catch(() => {});
					}}
				/>
				{t('layout.room.showResting')}
			</label>
			<label class="flex items-center gap-2">
				<input
					type="checkbox"
					checked={layout.room.board}
					onchange={(event) => {
						const shown = event.currentTarget.checked;
						void layout.changeRoom((room) => ({ ...room, board: shown })).catch(() => {});
					}}
				/>
				{t('layout.room.board')}
			</label>
		</div>
	{/if}

	<Room
		agents={roomAgents}
		{runs}
		requests={pendingRequests.data?.items ?? []}
		loading={status.isPending}
	/>

	{#if layout.room.board}
		<section class="flex flex-col gap-2" aria-labelledby="board-heading">
			<h2
				id="board-heading"
				class="text-xs font-semibold tracking-wide text-muted-foreground uppercase"
			>
				{t('room.board')}
			</h2>
			<HomeDashboard bind:this={board} {agents} {runs} status={status.data} />
		</section>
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
