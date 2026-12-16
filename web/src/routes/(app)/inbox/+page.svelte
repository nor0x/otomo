<script lang="ts">
	import { Inbox, MessageSquare } from '@lucide/svelte';
	import { createInfiniteQuery, createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import {
		inputQueryKeys,
		listInputRequests,
		type ApprovalPayload,
		type InputRequest,
		type QuestionPayload
	} from '#lib/api/inputs.ts';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import InputRequestCard from '#lib/components/inputs/input-request-card.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { inbox } from '#lib/state/inbox.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { ago } from '#lib/i18n/format.ts';

	// Spec 15 §7: every pending question and approval across agents, newest first, answerable here.

	let agentId = $state('');
	let history = $state(false);

	const queryClient = useQueryClient();
	const agents = createQuery(() => ({
		queryKey: queryKeys.agents(false),
		queryFn: () => listAgents(false)
	}));
	const requests = createInfiniteQuery(() => ({
		queryKey: inputQueryKeys.list(history ? 'all' : 'Pending', agentId || undefined),
		queryFn: ({ pageParam }) =>
			listInputRequests({
				status: history ? undefined : 'Pending',
				agentId: agentId || undefined,
				cursor: pageParam,
				limit: 30
			}),
		initialPageParam: undefined as string | undefined,
		getNextPageParam: (page) => page.nextCursor ?? undefined
	}));

	const items = $derived(requests.data?.pages.flatMap((p) => p.items) ?? []);

	// Requests created or answered elsewhere (another tab, the chat, a timeout) refresh the list.
	let seen = inbox.changes;
	$effect(() => {
		if (inbox.changes === seen) return;
		seen = inbox.changes;
		void queryClient.invalidateQueries({ queryKey: inputQueryKeys.all });
	});

	function resolution(request: InputRequest) {
		if (request.status === 'Pending') return null;
		return {
			response: request.response,
			answeredBy:
				request.status === 'Answered'
					? ('User' as const)
					: request.status === 'Expired'
						? ('Timeout' as const)
						: ('Cancelled' as const)
		};
	}
</script>

<PageHeader title={t('nav.inbox')}>
	{#snippet actions()}
		<div class="flex flex-wrap items-center gap-3">
			<select
				aria-label={t('inbox.filterAgent')}
				bind:value={agentId}
				class="h-9 rounded-md border border-input bg-surface px-3 text-sm shadow-xs"
			>
				<option value="">{t('inbox.allAgents')}</option>
				{#each agents.data ?? [] as agent (agent.id)}
					<option value={agent.id}>{agent.name}</option>
				{/each}
			</select>
			<label class="flex items-center gap-2 text-sm text-muted-foreground">
				<input type="checkbox" class="accent-primary" bind:checked={history} />
				{t('inbox.showAnswered')}
			</label>
		</div>
	{/snippet}
</PageHeader>

<div class="mx-auto flex max-w-3xl flex-col gap-4 p-4 sm:p-6" data-testid="inbox">
	{#if requests.isError}
		<p role="alert" class="text-sm text-destructive">{requests.error?.message}</p>
	{:else if requests.isSuccess && items.length === 0}
		<EmptyState icon={Inbox} title={t('inbox.empty.title')} body={t('inbox.empty.body')} />
	{:else}
		<ul class="flex flex-col gap-4">
			{#each items as request (request.id)}
				<li class="flex flex-col gap-1.5" data-testid="inbox-item">
					<div class="flex items-center gap-2 text-xs text-muted-foreground">
						<span class="font-medium text-foreground">{request.agentName}</span>
						{#if request.delegatedByAgentName}
							<span class="shrink-0" data-testid="delegated-by">
								{t('inbox.delegatedBy', { agent: request.delegatedByAgentName })}
							</span>
						{/if}
						<span aria-hidden="true">·</span>
						<a
							href="/agents/{request.agentId}/threads/{request.threadId}"
							class="inline-flex min-w-0 items-center gap-1 hover:underline"
						>
							<MessageSquare class="size-3 shrink-0" />
							<span class="truncate">{request.threadTitle || t('inbox.untitled')}</span>
						</a>
						<span class="ml-auto shrink-0">{ago(request.createdAt)}</span>
					</div>
					<InputRequestCard
						id={request.id}
						payload={request.payload as QuestionPayload | ApprovalPayload}
						resolution={resolution(request)}
						agentName={request.agentName}
						onresolved={() => void inbox.refreshCount()}
					/>
				</li>
			{/each}
		</ul>
		{#if requests.hasNextPage}
			<Button
				variant="outline"
				class="self-center"
				disabled={requests.isFetchingNextPage}
				onclick={() => void requests.fetchNextPage()}
			>
				{t('inbox.loadMore')}
			</Button>
		{/if}
	{/if}
</div>
