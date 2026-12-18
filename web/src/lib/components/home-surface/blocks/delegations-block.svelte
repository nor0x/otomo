<script lang="ts">
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { stringOption } from '#lib/home/block-context.ts';
	import { useHomeData } from '#lib/home/data.svelte.ts';
	import { ago } from '#lib/i18n/format.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// `delegations` (spec 26 §5.4): who delegates to whom, as a graph of avatars joined by lines (active ones
	// animated) or as a list. `scope`: `active` (default) or `24h`.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const home = useHomeData(['delegations', 'agents']);
	const scope = $derived(stringOption(options, 'scope') === '24h' ? '24h' : 'active');
	const layout = $derived(stringOption(options, 'layout') === 'list' ? 'list' : 'graph');
	const isActive = (state: string) =>
		state === 'queued' || state === 'running' || state === 'waiting';
	const delegations = $derived(
		(home.data.delegations ?? []).filter((d) => scope === '24h' || isActive(d.state))
	);
	const agentOf = (id: string) => home.data.agents?.find((a) => a.id === id);

	// The graph: the agents involved on a circle.
	const nodes = $derived.by(() => {
		const ids = [...new Set(delegations.flatMap((d) => [d.fromAgentId, d.toAgentId]))];
		const radius = ids.length > 1 ? 38 : 0;
		return new Map(
			ids.map((id, i) => {
				const angle = (i / ids.length) * Math.PI * 2 - Math.PI / 2;
				return [id, { x: 50 + radius * Math.cos(angle), y: 50 + radius * Math.sin(angle) }];
			})
		);
	});
</script>

{#if !home.data.delegations}
	<BlockNote kind="loading">{t('common.loading')}</BlockNote>
{:else if delegations.length === 0}
	<BlockNote>
		{t(scope === 'active' ? 'home.delegations.noneActive' : 'home.delegations.none')}
	</BlockNote>
{:else if layout === 'list'}
	<ul class="flex flex-col gap-2" data-testid="home-delegations" data-layout="list">
		{#each delegations as d (d.id)}
			{@const from = agentOf(d.fromAgentId)}
			{@const to = agentOf(d.toAgentId)}
			<li
				class="flex items-center gap-2 text-sm"
				data-testid="home-delegation"
				data-state={d.state}
			>
				<span class="truncate font-medium">{from?.name ?? '?'}</span>→<span
					class="truncate font-medium"
				>
					{to?.name ?? '?'}
				</span>
				<span class="truncate text-xs text-muted-foreground">{d.task}</span>
				<span class="ml-auto shrink-0 text-xs text-muted-foreground">
					{t(`home.delegations.state.${d.state}` as MessageKey)} · {ago(d.startedAt)}
				</span>
			</li>
		{/each}
	</ul>
{:else}
	<div
		class="relative aspect-square max-h-full w-full"
		data-testid="home-delegations"
		data-layout="graph"
	>
		<svg viewBox="0 0 100 100" class="absolute inset-0 h-full w-full" aria-hidden="true">
			{#each delegations as d (d.id)}
				{@const a = nodes.get(d.fromAgentId)!}
				{@const b = nodes.get(d.toAgentId)!}
				<line
					x1={a.x}
					y1={a.y}
					x2={b.x}
					y2={b.y}
					stroke="var(--primary)"
					stroke-width="0.8"
					stroke-dasharray={isActive(d.state) ? '3 2' : undefined}
					class={isActive(d.state) ? 'home-delegation-active' : 'opacity-40'}
					data-testid="home-delegation"
					data-state={d.state}
				/>
			{/each}
		</svg>
		{#each [...nodes] as [id, point] (id)}
			{@const agent = agentOf(id)}
			{#if agent}
				<a
					href="/agents/{id}"
					class="absolute -translate-x-1/2 -translate-y-1/2"
					style:left="{point.x}%"
					style:top="{point.y}%"
					title={agent.name}
				>
					<AgentAvatar
						seed={agent.avatarSeed}
						agentId={id}
						size={36}
						label={agent.name}
						mode="static"
					/>
				</a>
			{/if}
		{/each}
	</div>
{/if}

<style>
	.home-delegation-active {
		animation: home-delegation-flow 1s linear infinite;
	}
	@keyframes home-delegation-flow {
		to {
			stroke-dashoffset: -5;
		}
	}
</style>
