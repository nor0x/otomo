<script lang="ts">
	import { onDestroy } from 'svelte';
	import { flip } from 'svelte/animate';
	import { prefersReducedMotion } from 'svelte/motion';
	import { crossfade } from 'svelte/transition';
	import { Plus, Square } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { ApiError } from '#lib/api/errors.ts';
	import type { InputRequest } from '#lib/api/inputs.ts';
	import { cancelRun, type Run } from '#lib/api/threads.ts';
	import { runsOfAgent } from '#lib/api/workspace.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { agentLife } from '#lib/avatars/agent-life.svelte.ts';
	import { neutralExpression } from '#lib/avatars/expression.ts';
	import type { LiveAgent } from '#lib/components/overview/live-agents.svelte.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { ago } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import { layout } from '#lib/state/layout.svelte.ts';
	import CrewComposer from './crew-composer.svelte';
	import NeedsYou from './needs-you.svelte';
	import { delegationsFromRuns, elapsed, groupAgents, pendingByAgent } from './room.ts';

	// The room (spec 23 §7.2, D63): the agents grouped by what they need from the user, not boxed in cards. Needs you
	// (pending requests or an error), Working (bubbles with the current activity, elapsed time and Stop; a dashed line
	// joins a delegator to its delegate), Around (idle, following the cursor), Resting (disabled, collapsed unless the
	// room option shows it). An agent moves between groups with a short animation (none with reduced motion).

	let {
		agents,
		runs,
		requests,
		loading,
		composer = true,
		shown = null
	}: {
		agents: LiveAgent[];
		runs: Run[];
		requests: InputRequest[];
		loading: boolean;
		/** The crew composer below the groups (the `room` block's `composer` option, spec 26 §5.4). */
		composer?: boolean;
		/** The groups to show (the `room` block's `groups` option); null shows all. */
		shown?: readonly ('needsYou' | 'working' | 'around' | 'resting')[] | null;
	} = $props();

	const visible = $derived({
		needs: !shown || shown.includes('needsYou'),
		working: !shown || shown.includes('working'),
		around: !shown || shown.includes('around'),
		resting: !shown || shown.includes('resting')
	});

	const pending = $derived(pendingByAgent(requests));
	const groups = $derived(
		groupAgents(
			agents.map((agent) => ({
				...agent,
				// The listed count can lag behind the requests just fetched.
				pendingInputCount: Math.max(agent.pendingInputCount, pending.get(agent.id)?.length ?? 0)
			}))
		)
	);

	let now = $state(Date.now());
	const timer = setInterval(() => (now = Date.now()), 1000);
	onDestroy(() => clearInterval(timer));

	const duration = $derived(prefersReducedMotion.current ? 0 : 280);
	const [send, receive] = crossfade({ duration: () => duration });

	let room = $state<HTMLElement>();
	const avatarOf = (id: string) =>
		room?.querySelector<HTMLElement>(`[data-room-avatar="${id}"]`) ?? null;
	// From `agent.status`; before the first event (a fresh load) from the running runs: the agents of running child
	// runs whose parent run is the agent's.
	const derivedDelegates = $derived(delegationsFromRuns(runs));
	const delegatesOf = (id: string) =>
		agentLife.status.get(id)?.delegatingToAgentIds ?? derivedDelegates.get(id) ?? [];
	const lastErrorOf = (agent: LiveAgent) =>
		agentLife.status.get(agent.id)?.lastErrorCode ?? agent.lastErrorCode ?? null;
	const expression = (agent: LiveAgent) =>
		agentLife.expressionOf(agent, { findDelegate: (ids) => avatarOf(ids[0]) });

	// Dashed lines from a delegator to its delegates, measured after layout (and again after the move animation).
	let lines = $state<{ key: string; x1: number; y1: number; x2: number; y2: number }[]>([]);
	let size = $state(0);
	function measure() {
		if (!room) return;
		const box = room.getBoundingClientRect();
		const center = (el: HTMLElement) => {
			const r = el.getBoundingClientRect();
			return { x: r.left + r.width / 2 - box.left, y: r.top + r.height / 2 - box.top };
		};
		lines = groups.working.flatMap((agent) =>
			delegatesOf(agent.id).flatMap((delegate) => {
				const from = avatarOf(agent.id);
				const to = avatarOf(delegate);
				if (!from || !to) return [];
				const a = center(from);
				const b = center(to);
				return [{ key: `${agent.id}:${delegate}`, x1: a.x, y1: a.y, x2: b.x, y2: b.y }];
			})
		);
	}
	$effect(() => {
		void groups;
		void size;
		for (const agent of groups.working) void delegatesOf(agent.id);
		const frame = requestAnimationFrame(measure);
		const later = setTimeout(measure, duration + 50);
		return () => {
			cancelAnimationFrame(frame);
			clearTimeout(later);
		};
	});
	$effect(() => {
		if (!room) return;
		const observer = new ResizeObserver(() => (size += 1));
		observer.observe(room);
		return () => observer.disconnect();
	});

	let stopping = $state<Record<string, boolean>>({});
	async function stop(agent: LiveAgent) {
		stopping[agent.id] = true;
		try {
			await Promise.all(runsOfAgent(runs, agent.id).map((run) => cancelRun(run.id)));
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('chat.composer.stopFailed'));
		} finally {
			stopping[agent.id] = false;
		}
	}

	function startedAt(agentId: string): string | null {
		const started = runsOfAgent(runs, agentId)
			.map((run) => run.startedAt ?? run.createdAt)
			.filter((at): at is string => !!at)
			.sort();
		return started[0] ?? null;
	}

	const composerAgents = $derived(agents.filter((agent) => agent.enabled));
	const headingClass = 'text-xs font-semibold tracking-wide text-muted-foreground uppercase';
</script>

<div bind:this={room} class="relative flex flex-col gap-8" data-testid="room">
	{#if lines.length}
		<svg class="pointer-events-none absolute inset-0 size-full overflow-visible" aria-hidden="true">
			{#each lines as line (line.key)}
				<line
					x1={line.x1}
					y1={line.y1}
					x2={line.x2}
					y2={line.y2}
					class="stroke-muted-foreground/60"
					stroke-width="1.5"
					stroke-dasharray="4 5"
					data-testid="room-delegation"
				/>
			{/each}
		</svg>
	{/if}

	{#if !loading && agents.length === 0}
		<div class="flex flex-col items-center gap-4 py-10 text-center" data-testid="room-empty">
			<div class="relative rounded-2xl border bg-surface px-4 py-2 text-sm shadow-xs">
				{t('room.empty.bubble')}
			</div>
			<AgentAvatar
				seed="otomo"
				size={128}
				interactive
				expression={{ ...neutralExpression, mood: 'happy' }}
			/>
			<Button href="/agents/new"><Plus />{t('room.empty.create')}</Button>
		</div>
	{/if}

	{#if visible.needs && groups.needs.length}
		<section class="flex flex-col gap-3" data-testid="room-group" data-group="needs">
			<h2 class={headingClass}>{t('room.needs')}</h2>
			<ul class="flex flex-col gap-3">
				{#each groups.needs as agent (agent.id)}
					<li
						class="flex items-center gap-4"
						data-testid="room-agent"
						data-agent={agent.id}
						data-group="needs"
						in:receive={{ key: agent.id }}
						out:send={{ key: agent.id }}
						animate:flip={{ duration }}
					>
						<a href="/agents/{agent.id}" class="shrink-0 rounded-full" aria-label={agent.name}>
							<span data-room-avatar={agent.id} class="block">
								<AgentAvatar
									seed={agent.appearance.avatarSeed}
									agentId={agent.id}
									size={64}
									interactive
									expression={expression(agent)}
									reaction={agentLife.reactions.get(agent.id)}
								/>
							</span>
						</a>
						<NeedsYou
							agentId={agent.id}
							agentName={agent.name}
							requests={pending.get(agent.id) ?? []}
							errorCode={agent.status === 'Error' ? lastErrorOf(agent) : null}
						/>
					</li>
				{/each}
			</ul>
		</section>
	{/if}

	{#if visible.working && groups.working.length}
		<section class="flex flex-col gap-3" data-testid="room-group" data-group="working">
			<h2 class={headingClass}>{t('room.working')}</h2>
			<ul class="flex flex-wrap gap-x-12 gap-y-6">
				{#each groups.working as agent (agent.id)}
					{@const since = startedAt(agent.id)}
					<li
						class="group flex items-start gap-3"
						data-testid="room-agent"
						data-agent={agent.id}
						data-group="working"
						in:receive={{ key: agent.id }}
						out:send={{ key: agent.id }}
						animate:flip={{ duration }}
					>
						<a href="/agents/{agent.id}" class="flex w-20 shrink-0 flex-col items-center gap-1">
							<span data-room-avatar={agent.id} class="block">
								<AgentAvatar
									seed={agent.appearance.avatarSeed}
									agentId={agent.id}
									size={64}
									interactive
									expression={expression(agent)}
									reaction={agentLife.reactions.get(agent.id)}
								/>
							</span>
							<span class="w-full truncate text-center text-xs font-medium">{agent.name}</span>
						</a>
						<div class="flex flex-col items-start gap-1.5 pt-2">
							<div
								class="max-w-64 rounded-2xl rounded-tl-sm border bg-surface px-3 py-2 text-sm shadow-xs"
								data-testid="room-bubble"
							>
								{agent.currentActivity || t('room.thinking')}
							</div>
							<div class="flex items-center gap-2 text-xs text-muted-foreground">
								{#if delegatesOf(agent.id).length}
									<span>{t('room.delegating')}</span>
								{/if}
								{#if since}<span class="tabular-nums" data-testid="room-elapsed">
										{elapsed(since, now)}
									</span>{/if}
								{#if runsOfAgent(runs, agent.id).length}
									<Button
										variant="outline"
										size="sm"
										class="h-6 px-2 opacity-0 group-focus-within:opacity-100 group-hover:opacity-100 focus-visible:opacity-100"
										disabled={stopping[agent.id]}
										aria-label={t('overview.stopAllOf', { name: agent.name })}
										data-testid="room-stop"
										onclick={() => void stop(agent)}
									>
										<Square class="fill-current" />{t('room.stop')}
									</Button>
								{/if}
							</div>
						</div>
					</li>
				{/each}
			</ul>
		</section>
	{/if}

	{#if visible.around && groups.around.length}
		<section class="flex flex-col gap-3" data-testid="room-group" data-group="around">
			<h2 class={headingClass}>{t('room.around')}</h2>
			<ul class="flex flex-wrap gap-4">
				{#each groups.around as agent (agent.id)}
					<li
						data-testid="room-agent"
						data-agent={agent.id}
						data-group="around"
						in:receive={{ key: agent.id }}
						out:send={{ key: agent.id }}
						animate:flip={{ duration }}
					>
						<a
							href="/agents/{agent.id}"
							class="flex w-20 flex-col items-center gap-1 rounded-lg p-1 hover:bg-muted/60"
							title={agent.lastActivityAt
								? t('overview.lastActivity', { time: ago(agent.lastActivityAt) })
								: undefined}
						>
							<span data-room-avatar={agent.id} class="block">
								<AgentAvatar
									seed={agent.appearance.avatarSeed}
									agentId={agent.id}
									size={48}
									interactive
									gaze="pointer"
									expression={expression(agent)}
									reaction={agentLife.reactions.get(agent.id)}
								/>
							</span>
							<span class="w-full truncate text-center text-xs">{agent.name}</span>
						</a>
					</li>
				{/each}
			</ul>
		</section>
	{/if}

	{#if visible.resting && groups.resting.length}
		<details class="group/resting" open={layout.room.showResting} data-testid="room-resting">
			<summary class="{headingClass} cursor-pointer select-none">
				{t('room.resting', { count: groups.resting.length })}
			</summary>
			<ul class="mt-3 flex flex-wrap gap-4">
				{#each groups.resting as agent (agent.id)}
					<li data-testid="room-agent" data-agent={agent.id} data-group="resting">
						<a
							href="/agents/{agent.id}"
							class="flex w-20 flex-col items-center gap-1 rounded-lg p-1 opacity-70 hover:bg-muted/60"
						>
							<span data-room-avatar={agent.id} class="block">
								<AgentAvatar
									seed={agent.appearance.avatarSeed}
									agentId={agent.id}
									size={40}
									doze
									expression={expression(agent)}
								/>
							</span>
							<span class="w-full truncate text-center text-xs">{agent.name}</span>
						</a>
					</li>
				{/each}
			</ul>
		</details>
	{/if}

	{#if composer && composerAgents.length}
		<CrewComposer agents={composerAgents} />
	{/if}
</div>
