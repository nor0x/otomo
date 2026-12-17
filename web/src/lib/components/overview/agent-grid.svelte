<script lang="ts">
	import { Bot, Box, MessageSquarePlus, Plus, Square } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { ApiError } from '#lib/api/errors.ts';
	import { cancelRun, type Run } from '#lib/api/threads.ts';
	import { runsOfAgent } from '#lib/api/workspace.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { agentLife } from '#lib/avatars/agent-life.svelte.ts';
	import AgentStatus from '#lib/components/agents/agent-status.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { ago } from '#lib/i18n/format.ts';
	import type { LiveAgent } from './live-agents.svelte.ts';

	// The agent grid of the overview (D18, spec 17 §7; the `agentGrid` widget of spec 20): status, current
	// activity, pending inputs, sandbox state, last activity and quick actions (open chat, new thread, stop all runs).

	let {
		agents,
		runs,
		loading,
		title
	}: { agents: LiveAgent[]; runs: Run[]; loading: boolean; title?: string } = $props();
	const headingId = $props.id();

	let stopping = $state<Record<string, boolean>>({});

	async function stopAll(agent: LiveAgent) {
		stopping[agent.id] = true;
		try {
			await Promise.all(runsOfAgent(runs, agent.id).map((run) => cancelRun(run.id)));
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('chat.composer.stopFailed'));
		} finally {
			stopping[agent.id] = false;
		}
	}
</script>

<section aria-labelledby={headingId} class="flex flex-col gap-3">
	<div class="flex min-h-8 items-center justify-between">
		<h2 id={headingId} class="text-sm font-semibold">{title || t('overview.agents')}</h2>
		{#if agents.length}
			<Button href="/agents/new" variant="ghost" size="sm"><Plus />{t('agents.new')}</Button>
		{/if}
	</div>
	{#if !loading && agents.length === 0}
		<Card>
			<EmptyState icon={Bot} title={t('agents.empty.title')} body={t('overview.noAgents')}>
				<Button href="/agents/new"><Plus />{t('agents.new')}</Button>
			</EmptyState>
		</Card>
	{:else}
		<ul class="grid gap-3 @lg:grid-cols-2 @4xl:grid-cols-3" data-testid="agent-grid">
			{#each agents as agent (agent.id)}
				<li>
					<Card
						class="flex h-full flex-col gap-3 p-4"
						data-testid="overview-agent"
						data-agent={agent.id}
						data-status={agent.status}
					>
						<a href="/agents/{agent.id}" class="flex items-center gap-3">
							<AgentAvatar
								seed={agent.appearance.avatarSeed}
								agentId={agent.id}
								size={40}
								expression={agentLife.expressionOf(agent)}
								reaction={agentLife.reactions.get(agent.id) ?? null}
							/>
							<div class="flex min-w-0 flex-col">
								<span class="truncate font-medium hover:underline">{agent.name}</span>
								<AgentStatus status={agent.status} />
							</div>
							{#if agent.pendingInputCount > 0}
								<span
									class="ml-auto rounded-full bg-status-waiting px-2 py-0.5 text-xs font-medium text-black"
									title={t('overview.pendingInputs', { count: agent.pendingInputCount })}
									data-testid="agent-pending"
								>
									{agent.pendingInputCount}
								</span>
							{/if}
						</a>
						<p
							class="line-clamp-2 min-h-5 text-sm text-muted-foreground"
							data-testid="agent-activity"
						>
							{#if agent.currentActivity}
								{agent.currentActivity}
							{:else if agent.activeRunCount > 0}
								{t('overview.runs', { count: agent.activeRunCount })}
							{:else if agent.description}
								{agent.description}
							{/if}
						</p>
						{#if agent.sandboxStatus || agent.lastActivityAt}
							<p class="flex flex-wrap items-center gap-x-3 gap-y-1 text-xs text-muted-foreground">
								{#if agent.sandboxStatus}
									<span class="inline-flex items-center gap-1" data-testid="agent-sandbox">
										<Box class="size-3.5" />
										{t(`sandbox.status.${agent.sandboxStatus}`)}
									</span>
								{/if}
								{#if agent.lastActivityAt}
									<span data-testid="agent-last-activity">
										{t('overview.lastActivity', { time: ago(agent.lastActivityAt) })}
									</span>
								{/if}
							</p>
						{/if}
						<div class="mt-auto flex items-center gap-2">
							<Button href="/agents/{agent.id}" variant="outline" size="sm">
								{t('overview.openChat')}
							</Button>
							<Button
								href="/agents/{agent.id}/threads/new"
								variant="ghost"
								size="sm"
								aria-label={t('overview.newChatWith', { name: agent.name })}
								title={t('chat.newThread')}
							>
								<MessageSquarePlus />
							</Button>
							{#if runsOfAgent(runs, agent.id).length}
								<Button
									variant="ghost"
									size="sm"
									class="ml-auto"
									disabled={stopping[agent.id]}
									aria-label={t('overview.stopAllOf', { name: agent.name })}
									title={t('overview.stopAll')}
									onclick={() => stopAll(agent)}
								>
									<Square class="fill-current" />
								</Button>
							{/if}
						</div>
					</Card>
				</li>
			{/each}
		</ul>
	{/if}
</section>
