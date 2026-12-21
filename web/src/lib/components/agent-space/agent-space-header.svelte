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
	import {
		useAgentSpaceBar,
		wideQuery
	} from '#lib/components/agent-space/agent-space-bar.svelte.ts';
	import AgentStatus from '#lib/components/agents/agent-status.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { cn } from '#lib/utils.ts';

	// The agent space's header (spec 23 §7.3): the living avatar, name, @slug and description, the live status with
	// the current activity and Stop, then the tabs. A faint wash of the avatar's light color is decoration only. On
	// phones it keeps the avatar (which opens the agent switcher), the name and the status.

	let { agent }: { agent: Agent } = $props();

	const wide = new MediaQuery(wideQuery);
	const bar = useAgentSpaceBar();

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

	// The phone row starts scrolled so the open tab shows, and fades at an edge with more beyond it.
	let strip = $state<HTMLElement>();
	let more = $state({ before: false, after: false });
	function measure() {
		if (!strip) return;
		const { scrollLeft, scrollWidth, clientWidth } = strip;
		more = { before: scrollLeft > 1, after: scrollLeft + clientWidth < scrollWidth - 1 };
	}
	$effect(() => {
		void segment;
		const active = strip?.querySelector<HTMLElement>('[aria-current="page"]');
		if (!strip || !active) return;
		const end = active.offsetLeft + active.offsetWidth - strip.clientWidth;
		strip.scrollLeft = end > 0 ? end + 8 : 0;
		measure();
	});
	$effect(() => {
		if (!strip) return;
		const observer = new ResizeObserver(measure);
		observer.observe(strip);
		for (const child of strip.children) observer.observe(child);
		return () => observer.disconnect();
	});
	const fade = $derived(
		`linear-gradient(to right, ${more.before ? 'transparent' : 'black'}, black 1.5rem, black calc(100% - 1.5rem), ${more.after ? 'transparent' : 'black'})`
	);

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
	data-layout={wide.current ? 'full' : 'row'}
>
	{#if wide.current}
		<div class="flex items-center gap-4 px-6 pt-4 lg:pr-14">
			<button
				type="button"
				class="pointer-events-none shrink-0 rounded-full"
				aria-label={t('rail.switchAgent')}
				data-testid="open-agent-switcher"
				onclick={() => (shell.switcherOpen = true)}
			>
				<AgentAvatar
					seed={agent.appearance.avatarSeed}
					agentId={agent.id}
					size={56}
					expression={agentLife.expressionOf(agent)}
					reaction={agentLife.reactions.get(agent.id)}
					interactive
				/>
			</button>
			<div class="flex min-w-0 flex-1 flex-col">
				<div class="flex min-w-0 items-baseline gap-2">
					<h1 class="truncate text-lg font-semibold">{agent.name}</h1>
					<span class="truncate text-sm text-muted-foreground">@{agent.slug}</span>
				</div>
				{#if agent.description}
					<p class="truncate text-sm text-muted-foreground">{agent.description}</p>
				{/if}
			</div>
			<div class="flex shrink-0 flex-col items-end gap-1">
				<div class="flex items-center gap-2 text-sm" data-testid="agent-space-status">
					<AgentStatus {status} />
					{#if activity}
						<span class="hidden max-w-64 truncate text-muted-foreground md:inline">{activity}</span>
					{/if}
				</div>
				{@render cliBadge()}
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
		<!-- The nav, not the tabs, overlaps the header's bottom border: a tab hanging out of this scroll
		     container would make it scroll by a pixel. -->
		<nav
			aria-label={t('agentSpace.tabs')}
			class="mt-2 -mb-px flex [scrollbar-width:none] gap-1 overflow-x-auto overflow-y-hidden px-5 [&::-webkit-scrollbar]:hidden"
		>
			{#each tabs as tab (tab.id)}
				{@const active = tab.match.includes(segment)}
				<a
					href={tab.href}
					aria-current={active ? 'page' : undefined}
					data-tab={tab.id}
					class={cn(
						'border-b-2 px-3 py-2 text-sm whitespace-nowrap',
						active
							? 'border-primary font-medium'
							: 'border-transparent text-muted-foreground hover:text-foreground'
					)}
				>
					{t(tab.label)}
				</a>
			{/each}
		</nav>
	{:else}
		<!-- Phones: one row. The avatar opens the agent switcher; name, status, the page's subtitle and the tabs
		     scroll sideways between it and the page's actions. -->
		<div class="flex h-12 items-center gap-1 pr-1 pl-2">
			<button
				type="button"
				class="shrink-0 rounded-full"
				aria-label={t('rail.switchAgent')}
				data-testid="open-agent-switcher"
				onclick={() => (shell.switcherOpen = true)}
			>
				<AgentAvatar
					seed={agent.appearance.avatarSeed}
					agentId={agent.id}
					size={32}
					expression={agentLife.expressionOf(agent)}
					reaction={agentLife.reactions.get(agent.id)}
					interactive={false}
				/>
			</button>
			<div
				bind:this={strip}
				class="relative flex h-full min-w-0 flex-1 [scrollbar-width:none] items-center gap-3 overflow-x-auto px-1 [&::-webkit-scrollbar]:hidden"
				style:mask-image={fade}
				onscroll={measure}
				data-testid="agent-space-row"
			>
				<div class="flex max-w-36 min-w-0 shrink-0 flex-col">
					<div class="flex min-w-0 items-center gap-1.5" data-testid="agent-space-status">
						<h1 class="truncate text-sm font-semibold">{agent.name}</h1>
						<AgentStatus {status} />
					</div>
					{@render bar?.content?.subtitle?.()}
				</div>
				{@render cliBadge()}
				<nav aria-label={t('agentSpace.tabs')} class="flex shrink-0 gap-0.5">
					{#each tabs as tab (tab.id)}
						{@const active = tab.match.includes(segment)}
						<a
							href={tab.href}
							aria-current={active ? 'page' : undefined}
							data-tab={tab.id}
							class={cn(
								'rounded-full px-2.5 py-1 text-sm whitespace-nowrap',
								active
									? 'bg-foreground/10 font-medium'
									: 'text-muted-foreground hover:text-foreground'
							)}
						>
							{t(tab.label)}
						</a>
					{/each}
				</nav>
			</div>
			{#if running}
				<Button
					variant="ghost"
					size="icon"
					disabled={stopping}
					onclick={() => void stop()}
					aria-label={t('overview.stopAllOf', { name: agent.name })}
					title={t('room.stop')}
					data-testid="agent-space-stop"
				>
					<Square class="fill-current" />
				</Button>
			{/if}
			{@render bar?.content?.actions?.()}
		</div>
	{/if}
</header>

{#snippet cliBadge()}
	<!-- With a CLI account the agent needs no install or sign-in of its own (spec 28 §6.5). -->
	{#if external && cli.data && cli.data.auth !== 'Account'}
		{@const state = cliState(cli.data)}
		<span
			class={cn(
				'shrink-0 rounded-full border px-2 text-xs whitespace-nowrap',
				state === 'ready' ? 'text-muted-foreground' : 'border-status-waiting'
			)}
			data-testid="agent-space-cli"
			data-state={state}
		>
			{t(`agentSpace.cli.${state}`)}
		</span>
	{/if}
{/snippet}
