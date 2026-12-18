<script lang="ts">
	import { ArrowLeft } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import LogsView from '#lib/components/logs/logs-view.svelte';
	import { getAgent, queryKeys } from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';

	// An agent's logs (spec 18 §7, spec 19 §5.2 `/agents/[agentId]/logs`).

	const id = $derived(page.params.id ?? '');
	const agent = createQuery(() => ({
		queryKey: queryKeys.agent(id),
		queryFn: () => getAgent(id)
	}));
	const name = $derived(agent.data?.agent.name ?? '…');
</script>

<PageHeader title={t('logs.agentTitle', { name })}>
	{#snippet actions()}
		<Button variant="ghost" size="sm" href="/agents/{id}">
			<ArrowLeft />{t('logs.backToChat')}
		</Button>
	{/snippet}
</PageHeader>

<div class="flex h-[calc(100dvh-8rem)] min-h-96 flex-col p-4 sm:p-6 lg:h-[calc(100dvh-4rem)]">
	{#key id}
		<LogsView agentId={id} />
	{/key}
</div>
