<script lang="ts">
	import { Bot, MessageSquarePlus, Plus } from '@lucide/svelte';
	import AgentAvatar from '#lib/components/agents/agent-avatar.svelte';
	import AgentStatus from '#lib/components/agents/agent-status.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { t } from '#lib/i18n/t.ts';
	import type { LiveAgent } from './live-agents.svelte.ts';

	// The agent grid of the overview (D18; becomes the `agentGrid` widget with spec 20).

	let { agents, loading }: { agents: LiveAgent[]; loading: boolean } = $props();
</script>

<section aria-labelledby="overview-agents" class="flex flex-col gap-3">
	<div class="flex min-h-8 items-center justify-between">
		<h2 id="overview-agents" class="text-sm font-semibold">{t('overview.agents')}</h2>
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
		<ul class="grid gap-3 sm:grid-cols-2 xl:grid-cols-3" data-testid="agent-grid">
			{#each agents as agent (agent.id)}
				<li>
					<Card
						class="flex h-full flex-col gap-3 p-4"
						data-testid="overview-agent"
						data-agent={agent.id}
						data-status={agent.status}
					>
						<a href="/agents/{agent.id}" class="flex items-center gap-3">
							<AgentAvatar appearance={agent.appearance} />
							<div class="flex min-w-0 flex-col">
								<span class="truncate font-medium hover:underline">{agent.name}</span>
								<AgentStatus status={agent.status} />
							</div>
							{#if agent.pendingInputCount > 0}
								<span
									class="ml-auto rounded-full bg-status-waiting px-2 py-0.5 text-xs font-medium text-black"
									title={t('overview.pendingInputs', { count: agent.pendingInputCount })}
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
						</div>
					</Card>
				</li>
			{/each}
		</ul>
	{/if}
</section>
