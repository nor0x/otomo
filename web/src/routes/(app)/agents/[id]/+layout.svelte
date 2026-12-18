<script lang="ts">
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import { getAgent, queryKeys } from '#lib/api/agents.ts';
	import AgentSpaceHeader from '#lib/components/agent-space/agent-space-header.svelte';
	import { refreshAgentsOnEvents } from '#lib/components/agents/agent-events.ts';
	import type { LayoutProps } from './$types';

	// The agent space (spec 23 §7.3, D63): one header with the agent's face, status and tabs (Chat, Computer when it
	// has a sandbox, Activity, Settings) above every page of the agent.

	let { children }: LayoutProps = $props();

	const id = $derived(page.params.id ?? '');
	refreshAgentsOnEvents(useQueryClient());
	const agent = createQuery(() => ({
		queryKey: queryKeys.agent(id),
		queryFn: () => getAgent(id),
		enabled: !!id
	}));
</script>

<div class="flex h-full min-h-0 flex-col">
	{#if agent.data}
		<AgentSpaceHeader agent={agent.data.agent} />
	{/if}
	<div class="min-h-0 flex-1 overflow-y-auto">
		{@render children()}
	</div>
</div>
