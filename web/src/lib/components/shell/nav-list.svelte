<script lang="ts">
	import { PinOff } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { agentLife } from '#lib/avatars/agent-life.svelte.ts';
	import { inbox } from '#lib/state/inbox.svelte.ts';
	import { layout } from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import { isActive, sidebarItems } from './nav.ts';

	// The sidebar's navigation (spec 19 §6.2) as the `layout` preference says (spec 20 §6.2): the items the user shows,
	// in their order, then the pinned agents. `compact` is the collapsed sidebar: icons only.

	let { onnavigate, compact = false }: { onnavigate?: () => void; compact?: boolean } = $props();

	const items = $derived(sidebarItems(layout.navItems));
	const agents = createQuery(() => ({
		queryKey: queryKeys.agents(),
		queryFn: () => listAgents(),
		enabled: layout.pinnedAgentIds.length > 0
	}));
	const pinned = $derived.by(() => {
		const byId = new Map((agents.data ?? []).map((a) => [a.id, a]));
		return layout.pinnedAgentIds.flatMap((id) => byId.get(id) ?? []);
	});

	const linkClass =
		'flex items-center gap-3 rounded-md px-3 py-[calc(var(--spacing-density)*2)] text-sm text-muted-foreground transition-colors hover:bg-muted hover:text-foreground';
	const activeClass = 'bg-accent font-medium text-accent-foreground hover:bg-accent';
</script>

<ul class="flex flex-col gap-0.5" data-testid="nav-items">
	{#each items as item (item.href)}
		{@const active = isActive(item.href, page.url.pathname)}
		<li>
			<a
				href={item.href}
				onclick={onnavigate}
				aria-current={active ? 'page' : undefined}
				aria-label={compact ? t(item.label) : undefined}
				title={compact ? t(item.label) : undefined}
				data-nav={item.id}
				class={cn(linkClass, compact && 'justify-center px-0', active && activeClass)}
			>
				<span class="relative">
					<item.icon class="size-4 shrink-0" />
					{#if compact && item.href === '/inbox' && inbox.pending > 0}
						<span class="absolute -top-1 -right-1.5 size-2 rounded-full bg-primary"></span>
					{/if}
				</span>
				{#if !compact}
					<span class="flex-1">{t(item.label)}</span>
					{#if item.href === '/inbox' && inbox.pending > 0}
						<span
							class="rounded-full bg-primary px-1.5 text-xs leading-5 font-medium text-primary-foreground"
							data-testid="inbox-badge"
							aria-label={t('inbox.badge', { count: inbox.pending })}
						>
							{inbox.pending}
						</span>
					{/if}
				{/if}
			</a>
		</li>
	{/each}
</ul>

{#if pinned.length}
	<div class="mt-4 flex flex-col gap-1" data-testid="pinned-agents">
		{#if !compact}
			<span class="px-3 text-xs font-medium text-muted-foreground">{t('layout.pinned')}</span>
		{/if}
		<ul class="flex flex-col gap-0.5">
			{#each pinned as agent (agent.id)}
				{@const active = isActive(`/agents/${agent.id}`, page.url.pathname)}
				<li class="group relative">
					<a
						href="/agents/{agent.id}"
						onclick={onnavigate}
						aria-current={active ? 'page' : undefined}
						aria-label={compact ? agent.name : undefined}
						title={compact ? agent.name : undefined}
						data-testid="pinned-agent"
						data-agent={agent.id}
						class={cn(linkClass, 'py-1', compact && 'justify-center px-0', active && activeClass)}
					>
						<AgentAvatar
							seed={agent.appearance.avatarSeed}
							agentId={agent.id}
							size={28}
							expression={agentLife.expressionOf(agent)}
						/>
						{#if !compact}<span class="min-w-0 flex-1 truncate pr-6">{agent.name}</span>{/if}
					</a>
					{#if !compact}
						<button
							type="button"
							class="absolute top-1/2 right-1.5 -translate-y-1/2 rounded p-1 text-muted-foreground opacity-0 group-hover:opacity-100 hover:bg-muted hover:text-foreground focus-visible:opacity-100"
							aria-label={t('layout.unpinAgent', { name: agent.name })}
							title={t('layout.unpin')}
							onclick={() => void layout.setPinned(agent.id, false).catch(() => {})}
						>
							<PinOff class="size-3.5" />
						</button>
					{/if}
				</li>
			{/each}
		</ul>
	</div>
{/if}
