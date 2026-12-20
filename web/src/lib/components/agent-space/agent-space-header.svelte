<script lang="ts">
	import { MediaQuery } from 'svelte/reactivity';
	import { Square } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import type { Agent } from '#lib/api/agents.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { cliState, getCliStatus, queryKeys as cliKeys } from '#lib/api/external-cli.ts';
	import { cancelRun } from '#lib/api/threads.ts';
	import { listAgentRuns } from '#lib/api/trace.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { agentLife } from '#lib/avatars/agent-life.svelte.ts';
	import { Avatomo } from '#lib/avatars/avatomo.ts';
	import { effectiveSeed } from '#lib/avatars/seeds.ts';
	import AgentStatus from '#lib/components/agents/agent-status.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { cn } from '#lib/utils.ts';

	// The agent space's header (spec 23 §7.3): the living avatar, name, @slug and description, the live status with
	// the current activity and Stop, then the tabs. A faint wash of the avatar's light color is decoration only. On
	// phones it keeps the avatar (which opens the agent switcher), the name and the status.

	let { agent }: { agent: Agent } = $props();

	const wide = new MediaQuery('min-width: 640px');

	const live = $derived(agentLife.status.get(agent.id));
	const status = $derived(live?.status ?? agent.status);
	const activity = $derived(live ? live.currentActivity : (agent.currentActivity ?? null));
	const running = $derived((live?.activeRunCount ?? 0) > 0 || status === 'Running');
	const tint = $derived(
		Avatomo.traits(effectiveSeed(agent.appearance.avatarSeed, agent.id)).colors.light
	);
	const external = $derived(agent.harnessKind === 'ExternalCli');
	const sandbox = $derived(agent.currentVersion.config.sandbox?.enabled === true);

	const cli = createQuery(() => ({
		queryKey: cliKeys.status(agent.id),
		queryFn: () => getCliStatus(agent.id),
		enabled: external
	}));

	type Tab = { id: string; href: string; label: MessageKey; match: string[] };
	const tabs = $derived<Tab[]>([
		{ id: 'chat', href: `/agents/${agent.id}`, label: 'agentSpace.tab.chat', match: ['threads'] },
		{
			id: 'profile',
			href: `/agents/${agent.id}/profile`,
			label: 'agentSpace.tab.profile',
			match: ['profile']
		},
		...(sandbox
			? [
					{
						id: 'computer',
						href: `/agents/${agent.id}/computer`,
						label: 'agentSpace.tab.computer' as MessageKey,
						match: ['computer']
					}
				]
			: []),
		{
			id: 'activity',
			href: `/agents/${agent.id}/activity`,
			label: 'agentSpace.tab.activity',
			match: ['activity']
		},
		{
			id: 'settings',
			href: `/agents/${agent.id}/settings`,
			label: 'agentSpace.tab.settings',
			match: ['settings']
		}
	]);
	const segment = $derived(page.url.pathname.split('/')[3] ?? 'threads');

	let stopping = $state(false);
	async function stop() {
		stopping = true;
		try {
			const active = (await listAgentRuns(agent.id, undefined, 100)).items.filter((run) =>
				['Queued', 'Running', 'WaitingForInput'].includes(run.status)
			);
			await Promise.all(active.map((run) => cancelRun(run.id)));
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('chat.composer.stopFailed'));
		} finally {
			stopping = false;
		}
	}
</script>

<header
	class="border-b"
	style:background-image="linear-gradient(to bottom, color-mix(in oklab, {tint} 18%, transparent), transparent)"
	data-testid="agent-space-header"
	data-agent={agent.id}
>
	<div class="flex items-center gap-3 px-3 pt-3 sm:gap-4 sm:px-6 sm:pt-4 lg:pr-14">
		<button
			type="button"
			class="shrink-0 rounded-full sm:pointer-events-none"
			aria-label={t('rail.switchAgent')}
			data-testid="open-agent-switcher"
			onclick={() => (shell.switcherOpen = true)}
		>
			<AgentAvatar
				seed={agent.appearance.avatarSeed}
				agentId={agent.id}
				size={wide.current ? 56 : 32}
				expression={agentLife.expressionOf(agent)}
				reaction={agentLife.reactions.get(agent.id)}
				interactive={wide.current}
			/>
		</button>
		<div class="flex min-w-0 flex-1 flex-col">
			<div class="flex min-w-0 items-baseline gap-2">
				<h1 class="truncate text-lg font-semibold">{agent.name}</h1>
				<span class="hidden truncate text-sm text-muted-foreground sm:inline">@{agent.slug}</span>
			</div>
			{#if agent.description}
				<p class="hidden truncate text-sm text-muted-foreground sm:block">{agent.description}</p>
			{/if}
		</div>
		<div class="flex shrink-0 flex-col items-end gap-1">
			<div class="flex items-center gap-2 text-sm" data-testid="agent-space-status">
				<AgentStatus {status} />
				{#if activity}
					<span class="hidden max-w-64 truncate text-muted-foreground md:inline">{activity}</span>
				{/if}
			</div>
			<!-- With a CLI account the agent needs no install or sign-in of its own (spec 28 §6.5). -->
			{#if external && cli.data && cli.data.auth !== 'Account'}
				{@const state = cliState(cli.data)}
				<span
					class={cn(
						'rounded-full border px-2 text-xs',
						state === 'ready' ? 'text-muted-foreground' : 'border-status-waiting'
					)}
					data-testid="agent-space-cli"
					data-state={state}
				>
					{t(`agentSpace.cli.${state}`)}
				</span>
			{/if}
			{#if running}
				<Button
					variant="outline"
					size="sm"
					class="h-7"
					disabled={stopping}
					onclick={() => void stop()}
					aria-label={t('overview.stopAllOf', { name: agent.name })}
					data-testid="agent-space-stop"
				>
					<Square class="fill-current" />{t('room.stop')}
				</Button>
			{/if}
		</div>
	</div>
	<nav aria-label={t('agentSpace.tabs')} class="mt-2 flex gap-1 overflow-x-auto px-2 sm:px-5">
		{#each tabs as tab (tab.id)}
			{@const active = tab.match.includes(segment)}
			<a
				href={tab.href}
				aria-current={active ? 'page' : undefined}
				data-tab={tab.id}
				class={cn(
					'-mb-px border-b-2 px-3 py-2 text-sm whitespace-nowrap',
					active
						? 'border-primary font-medium'
						: 'border-transparent text-muted-foreground hover:text-foreground'
				)}
			>
				{t(tab.label)}
			</a>
		{/each}
	</nav>
</header>
