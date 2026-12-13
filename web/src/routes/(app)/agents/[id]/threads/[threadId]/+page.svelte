<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import { getAgent, queryKeys } from '#lib/api/agents.ts';
	import ChatView from '#lib/components/chat/chat-view.svelte';

	const agentId = $derived(page.params.id ?? '');
	const threadId = $derived(page.params.threadId ?? '');
	const agentQuery = createQuery(() => ({
		queryKey: queryKeys.agent(agentId),
		queryFn: () => getAgent(agentId)
	}));
	const agent = $derived(agentQuery.data?.agent ?? null);
	const modelId = $derived(agent?.currentVersion.config.model.primary?.modelId ?? null);
</script>

{#key threadId}
	<ChatView {agentId} {threadId} {agent} {modelId} />
{/key}
