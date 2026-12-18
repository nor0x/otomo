<script lang="ts">
	import { Bot, Plus } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import AgentStatus from '#lib/components/agents/agent-status.svelte';
	import { refreshAgentsOnEvents } from '#lib/components/agents/agent-events.ts';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';
	import { page } from '$app/state';

	// The full agent list (spec 23 §7.7: the Library's Agents tile), with archived agents behind `?archived=true`.
	let archived = $state(page.url.searchParams.get('archived') === 'true');
	const agents = createQuery(() => ({
		queryKey: queryKeys.agents(archived),
		queryFn: () => listAgents(archived)
	}));
	refreshAgentsOnEvents(useQueryClient());
</script>

<PageHeader title={t('nav.agents')} library>
	{#snippet actions()}
		<div class="flex items-center gap-3">
			<label class="flex items-center gap-2 text-sm text-muted-foreground">
				<input type="checkbox" class="accent-primary" bind:checked={archived} />
				{t('agents.showArchived')}
			</label>
			<Button href="/agents/new"><Plus />{t('agents.new')}</Button>
		</div>
	{/snippet}
</PageHeader>

<div class="mx-auto flex max-w-5xl flex-col gap-4 p-4 sm:p-6">
	{#if agents.isError}
		<p role="alert" class="text-sm text-destructive">{agents.error?.message}</p>
	{:else if agents.isSuccess && agents.data.length === 0}
		<EmptyState icon={Bot} title={t('agents.empty.title')} body={t('agents.empty.body')}>
			{#if !archived}<Button href="/agents/new"><Plus />{t('agents.new')}</Button>{/if}
		</EmptyState>
	{:else if agents.data}
		<ul class="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
			{#each agents.data as agent (agent.id)}
				<li class="relative">
					<a href="/agents/{agent.id}" class="block h-full" data-testid="agent-card">
						<Card class="flex h-full flex-col gap-3 p-4 transition-colors hover:bg-muted/40">
							<div class="flex items-center gap-3">
								<AgentAvatar
									seed={agent.appearance.avatarSeed}
									agentId={agent.id}
									size={40}
									mode="static"
								/>
								<div class="flex min-w-0 flex-col">
									<span class="truncate font-medium">{agent.name}</span>
									<span class="truncate text-xs text-muted-foreground">@{agent.slug}</span>
								</div>
							</div>
							{#if agent.description}
								<p class="line-clamp-2 text-sm text-muted-foreground">{agent.description}</p>
							{/if}
							<div class="mt-auto flex items-center gap-2">
								<AgentStatus status={agent.status} />
								{#if agent.archivedAt}
									<span class="text-xs text-muted-foreground">· {t('agents.archived')}</span>
								{/if}
							</div>
						</Card>
					</a>
				</li>
			{/each}
		</ul>
	{/if}
</div>
