<script lang="ts">
	import { Inbox, MessageSquare } from '@lucide/svelte';
	import { createInfiniteQuery, createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import {
		inputQueryKeys,
		listInputRequests,
		type ApprovalPayload,
		type InputRequest,
		type QuestionPayload,
		type SecretPayload
	} from '#lib/api/inputs.ts';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import InputRequestCard from '#lib/components/inputs/input-request-card.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { inbox } from '#lib/state/inbox.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { ago } from '#lib/i18n/format.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import AgentFilterControl from '#lib/components/library/agent-filter-control.svelte';
	import { useAgentFilter } from '#lib/components/library/agent-filter.svelte.ts';

	// Spec 15 §7: every pending question and approval across agents, newest first, answerable here. Grouped by agent
	// (spec 23 §6.8), the agent whose request is newest first; `?agent=` keeps one agent's requests.

	const filter = useAgentFilter();
	const agentId = $derived(filter.id);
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
	const agentOf = $derived(new Map((agents.data ?? []).map((a) => [a.id, a])));
	// Items are newest first, so each group's first item decides the group's place.
	const groups = $derived.by(() => {
		const order: string[] = [];
		const byAgent: Record<string, InputRequest[]> = {};
		for (const item of items) {
			if (!byAgent[item.agentId]) {
				byAgent[item.agentId] = [];
				order.push(item.agentId);
			}
			byAgent[item.agentId].push(item);
		}
		return order.map((id) => ({ agentId: id, items: byAgent[id] }));
	});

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
			<AgentFilterControl agents={agents.data} value={agentId} onchange={filter.set} />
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
		<div class="flex flex-col gap-6">
			{#each groups as group (group.agentId)}
				{@const agent = agentOf.get(group.agentId)}
				<section
					class="flex flex-col gap-3"
					data-testid="inbox-group"
					data-agent={group.agentId}
					aria-labelledby="inbox-group-{group.agentId}"
				>
					<h2
						id="inbox-group-{group.agentId}"
						class="flex items-center gap-2 text-sm font-semibold"
					>
						{#if agent}
							<AgentAvatar
								seed={agent.appearance.avatarSeed}
								agentId={agent.id}
								size={28}
								mode="static"
							/>
						{/if}
						{group.items[0].agentName}
						<span class="font-normal text-muted-foreground">
							{t('inbox.groupCount', { count: group.items.length })}
						</span>
					</h2>
					<ul class="flex flex-col gap-4">
						{#each group.items as request (request.id)}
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
									payload={request.payload as QuestionPayload | ApprovalPayload | SecretPayload}
									resolution={resolution(request)}
									agentName={request.agentName}
									agentId={request.agentId}
									threadId={request.threadId}
									compact
									onresolved={() => void inbox.refreshCount()}
								/>
							</li>
						{/each}
					</ul>
				</section>
			{/each}
		</div>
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
