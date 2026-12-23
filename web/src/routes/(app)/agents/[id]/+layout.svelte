<script lang="ts">
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import { getAgent, queryKeys } from '#lib/api/agents.ts';
	import { provideAgentSpaceBar } from '#lib/components/agent-space/agent-space-bar.svelte.ts';
	import AgentSpaceHeader from '#lib/components/agent-space/agent-space-header.svelte';
	import { refreshAgentsOnEvents } from '#lib/components/agents/agent-events.ts';
	import type { LayoutProps } from './$types';

	// The agent space (spec 23 §7.3, D63): one header with the agent's face, status and tabs (Chat, Computer when it
	// has a sandbox, Activity, Settings) above every page of the agent. On phones it is one row, which the page below
	// can add to (the chat puts its thread title and actions there instead of a second header).

	let { children }: LayoutProps = $props();

	const id = $derived(page.params.id ?? '');
	refreshAgentsOnEvents(useQueryClient());
	provideAgentSpaceBar();
	const agent = createQuery(() => ({
		queryKey: queryKeys.agent(id),
		queryFn: () => getAgent(id),
		enabled: !!id
	}));
	// The chat fills the page and scrolls only inside its message and thread lists: the page itself never scrolls
	// there, so the header and the composer stay put. Other pages scroll as a whole.
	const chat = $derived(page.route.id?.startsWith('/(app)/agents/[id]/threads') ?? false);
</script>

<div class="flex h-full min-h-0 flex-col">
	{#if agent.data}
		<AgentSpaceHeader agent={agent.data.agent} />
	{/if}
	<div class={['relative min-h-0 flex-1', chat ? 'overflow-clip' : 'overflow-y-auto']}>
		{@render children()}
	</div>
</div>
