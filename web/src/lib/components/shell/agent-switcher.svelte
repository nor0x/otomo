<script lang="ts">
	import { page } from '$app/state';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { agentLife } from '#lib/avatars/agent-life.svelte.ts';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import { isActive } from './nav.ts';
	import { useRailAgents } from './rail-agents.svelte.ts';

	// The phone's agent switcher (spec 23 §7.1): every agent of the rail in a grid; the header avatar opens it.

	const agents = useRailAgents();
</script>

<Dialog
	bind:open={shell.switcherOpen}
	side="bottom"
	title={t('rail.switcher')}
	class="flex flex-col p-4"
>
	<h2 class="pb-3 text-sm font-semibold">{t('rail.switcher')}</h2>
	<ul class="grid grid-cols-4 gap-3 overflow-y-auto pb-2" data-testid="agent-switcher">
		{#each agents.list as { agent, pending } (agent.id)}
			{@const active = isActive(`/agents/${agent.id}`, page.url.pathname)}
			<li>
				<a
					href="/agents/{agent.id}"
					onclick={() => (shell.switcherOpen = false)}
					aria-current={active ? 'page' : undefined}
					data-testid="switcher-agent"
					data-agent={agent.id}
					class={cn(
						'flex flex-col items-center gap-1 rounded-lg p-2 text-center text-xs hover:bg-muted',
						active && 'bg-accent'
					)}
				>
					<span class="relative">
						<AgentAvatar
							seed={agent.appearance.avatarSeed}
							agentId={agent.id}
							size={48}
							expression={agentLife.expressionOf(agent)}
						/>
						{#if pending > 0}
							<span
								class="absolute -top-1 -right-1 min-w-4 rounded-full bg-primary px-1 text-[10px] leading-4 font-semibold text-primary-foreground"
								aria-hidden="true"
							>
								{pending}
							</span>
						{/if}
					</span>
					<span class="w-full truncate">{agent.name}</span>
				</a>
			</li>
		{/each}
	</ul>
</Dialog>
