<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import { getAgent, queryKeys } from '#lib/api/agents.ts';
	import { externalModelLabel } from '#lib/api/external-cli.ts';
	import ChatView from '#lib/components/chat/chat-view.svelte';

	const agentId = $derived(page.params.id ?? '');
	const threadId = $derived(page.params.threadId ?? '');
	const agentQuery = createQuery(() => ({
		queryKey: queryKeys.agent(agentId),
		queryFn: () => getAgent(agentId)
	}));
	const agent = $derived(agentQuery.data?.agent ?? null);
	// External CLI agents (spec 08) show their CLI and its model.
	const modelId = $derived.by(() => {
		const config = agent?.currentVersion.config;
		if (config?.harness.kind === 'ExternalCli' && config.harness.externalCli)
			return externalModelLabel(config.harness.externalCli);
		return config?.model.primary?.modelId ?? null;
	});
</script>

{#key threadId}
	<ChatView {agentId} {threadId} {agent} {modelId} />
{/key}
