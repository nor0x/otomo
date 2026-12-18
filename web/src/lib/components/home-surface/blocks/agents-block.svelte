<script lang="ts">
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { expressionFor } from '#lib/avatars/expression.ts';
	import { listOption, stringOption } from '#lib/home/block-context.ts';
	import { useHomeData } from '#lib/home/data.svelte.ts';
	import { findAgent } from '#lib/home/intents.ts';
	import { formatNumber } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// `agents` (spec 26 §5.4): agents as a grid, list or row of avatars, optionally only some or one group.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const home = useHomeData(['agents']);
	const view = $derived(stringOption(options, 'view') ?? 'grid');
	const show = $derived(
		listOption(options, 'show', ['activity', 'stats', 'description'] as const) ?? ['activity']
	);
	const agents = $derived.by(() => {
		const all = home.data.agents ?? [];
		const refs = listOption(options, 'agents');
		const chosen = refs?.length
			? refs.map((ref) => findAgent(all, ref)).filter((a) => a !== undefined)
			: all;
		const group = stringOption(options, 'group');
		return group ? chosen.filter((a) => a.group === group) : chosen;
	});
	const size = $derived(view === 'row' ? 40 : view === 'list' ? 32 : 56);
</script>

{#if !home.data.agents}
	<BlockNote kind="loading">{t('common.loading')}</BlockNote>
{:else if agents.length === 0}
	<BlockNote>{t('home.agents.none')}</BlockNote>
{:else}
	<ul
		class={[
			view === 'grid' && 'grid grid-cols-[repeat(auto-fill,minmax(7rem,1fr))] gap-3',
			view === 'list' && 'flex flex-col gap-2',
			view === 'row' && 'flex flex-wrap gap-2'
		]}
		data-testid="home-agents"
		data-view={view}
	>
		{#each agents as agent (agent.id)}
			<li data-agent={agent.id} data-group={agent.group} data-testid="home-agents-item">
				<a
					href="/agents/{agent.id}"
					class={[
						'flex gap-2 rounded-md hover:bg-accent/50',
						view === 'grid' ? 'flex-col items-center p-2 text-center' : 'items-center p-1'
					]}
					title={view === 'row' ? agent.name : undefined}
				>
					<AgentAvatar
						seed={agent.avatarSeed}
						agentId={agent.id}
						{size}
						label={view === 'row' ? agent.name : null}
						expression={expressionFor({ status: agent.status, currentActivity: agent.activity })}
					/>
					{#if view !== 'row'}
						<span class="flex min-w-0 flex-col">
							<span class="truncate text-sm font-medium">{agent.name}</span>
							{#if show.includes('activity')}
								<span class="truncate text-xs text-muted-foreground">
									{agent.activity ?? t(`agents.status.${agent.status}`)}
								</span>
							{/if}
							{#if show.includes('description') && agent.description}
								<span class="line-clamp-2 text-xs text-muted-foreground">{agent.description}</span>
							{/if}
							{#if show.includes('stats')}
								<span class="text-xs text-muted-foreground" data-testid="home-agents-stats">
									{t('home.agents.stats', {
										threads: agent.stats.threads,
										runs: agent.stats.runsToday,
										tokens: formatNumber(agent.stats.tokensToday)
									})}
								</span>
							{/if}
						</span>
					{/if}
				</a>
			</li>
		{/each}
	</ul>
{/if}
