<script lang="ts">
	import { Bot, MoreHorizontal, Pin, PinOff, Plus } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Menu from '#lib/components/ui/menu.svelte';
	import { layout } from '#lib/state/layout.svelte.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import AgentStatus from '#lib/components/agents/agent-status.svelte';
	import { refreshAgentsOnEvents } from '#lib/components/agents/agent-events.ts';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';

	let archived = $state(false);
	const agents = createQuery(() => ({
		queryKey: queryKeys.agents(archived),
		queryFn: () => listAgents(archived)
	}));
	refreshAgentsOnEvents(useQueryClient());

	// Pin or unpin an agent in the sidebar (the `layout` preference, spec 20 §6.2).
	function togglePin(id: string, pin: boolean) {
		layout.setInRail(id, pin).then(
			() => toast.success(pin ? t('layout.pinnedToast') : t('layout.unpinnedToast')),
			() => toast.error(layout.doc.error ?? t('settings.saveFailed'))
		);
	}
</script>

<PageHeader title={t('nav.agents')}>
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
				{@const pinned = layout.isInRail(agent.id)}
				<li class="relative">
					<a href="/agents/{agent.id}" class="block h-full" data-testid="agent-card">
						<Card class="flex h-full flex-col gap-3 p-4 transition-colors hover:bg-muted/40">
							<div class="flex items-center gap-3 pr-8">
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
					{#if !agent.archivedAt}
						<!-- Outside the card's link: a button may not sit inside one. -->
						<div class="absolute top-3 right-3">
							<Menu
								items={[
									{
										label: pinned ? t('layout.unpin') : t('layout.pin'),
										icon: pinned ? PinOff : Pin,
										onselect: () => togglePin(agent.id, !pinned)
									}
								]}
							>
								{#snippet trigger({ props })}
									<Button
										{...props}
										variant="ghost"
										size="icon"
										aria-label={t('agents.actionsOf', { name: agent.name })}
										data-testid="agent-menu"
									>
										<MoreHorizontal />
									</Button>
								{/snippet}
							</Menu>
						</div>
					{/if}
				</li>
			{/each}
		</ul>
	{/if}
</div>
