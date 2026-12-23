<script lang="ts">
	import { ago } from '#lib/i18n/format.ts';
	import { onDestroy } from 'svelte';
	import { Archive, LoaderCircle, Pin, Plus, Search, Users } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import { listThreads, threadKeys, type Thread } from '#lib/api/threads.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The agent's threads (spec 19 §6.3): pinned, recent, title search, "New chat"; archived on request. "Joined" lists
	// the host threads the agent answered in as a guest, with the host's avatar; its guest threads say "with <host>"
	// (spec 23 §7.6).

	let {
		agentId,
		activeThreadId,
		onnavigate
	}: { agentId: string; activeThreadId: string | null; onnavigate?: () => void } = $props();

	let query = $state('');
	let archived = $state(false);

	const queryClient = useQueryClient();
	const threads = createQuery(() => ({
		queryKey: threadKeys.list(agentId, archived),
		queryFn: () => listThreads(agentId, archived)
	}));

	const joinedQuery = createQuery(() => ({
		queryKey: threadKeys.joined(agentId),
		queryFn: () => listThreads(agentId, false, 'guest'),
		enabled: !archived
	}));
	const agentsQuery = createQuery(() => ({
		queryKey: queryKeys.agents(false),
		queryFn: () => listAgents(false)
	}));
	const agentOf = (id: string | null | undefined) =>
		id ? agentsQuery.data?.find((a) => a.id === id) : undefined;

	// Titles, activity and running state change with these workspace events.
	let hub;
	try {
		hub = useHub();
	} catch {
		hub = null; // outside the app shell (component tests)
	}
	if (hub) {
		const refresh = (event: { data: { agentId: string } }) => {
			if (event.data.agentId === agentId)
				void queryClient.invalidateQueries({ queryKey: ['threads', agentId] });
			else if (joinedQuery.data?.some((thread) => thread.agentId === event.data.agentId))
				void queryClient.invalidateQueries({ queryKey: threadKeys.joined(agentId) });
		};
		const offs = [
			hub.on<{ agentId: string }>('thread.updated', refresh),
			hub.on<{ agentId: string }>('run.status', refresh)
		];
		onDestroy(() => offs.forEach((off) => off()));
	}

	const filtered = $derived.by(() => {
		const q = query.trim().toLowerCase();
		const all = threads.data ?? [];
		return q ? all.filter((thread) => titleOf(thread).toLowerCase().includes(q)) : all;
	});
	const joined = $derived.by(() => {
		if (archived) return [];
		const q = query.trim().toLowerCase();
		const all = joinedQuery.data ?? [];
		return q ? all.filter((thread) => titleOf(thread).toLowerCase().includes(q)) : all;
	});
	const pinned = $derived(filtered.filter((thread) => thread.pinned));
	const recent = $derived(filtered.filter((thread) => !thread.pinned));

	function titleOf(thread: Thread): string {
		return thread.title || t('chat.newThread');
	}
</script>

{#snippet item(thread: Thread)}
	<li>
		<a
			href="/agents/{agentId}/threads/{thread.id}"
			class={cn(
				'flex flex-col gap-0.5 rounded-md px-2 py-1.5 text-sm hover:bg-muted',
				thread.id === activeThreadId && 'bg-accent text-accent-foreground hover:bg-accent'
			)}
			aria-current={thread.id === activeThreadId ? 'page' : undefined}
			onclick={() => onnavigate?.()}
			data-testid="thread-item"
			data-thread={thread.id}
		>
			<span class="flex items-center gap-1.5">
				{#if thread.activeRunId}
					<LoaderCircle
						class="size-3 shrink-0 animate-spin text-status-running motion-reduce:animate-none"
						aria-label={t('chat.threads.running')}
					/>
				{/if}
				<span class="truncate">{titleOf(thread)}</span>
			</span>
			{#if thread.parentAgentId && agentOf(thread.parentAgentId)}
				<span
					class="w-fit rounded bg-muted px-1 text-xs text-muted-foreground"
					data-testid="thread-with"
				>
					{t('chat.threads.with', { agent: agentOf(thread.parentAgentId)?.name ?? '' })}
				</span>
			{/if}
			<span class="text-xs text-muted-foreground">
				{ago(thread.lastEntryAt ?? thread.createdAt)}
			</span>
		</a>
	</li>
{/snippet}

<nav
	class="flex h-full min-h-0 flex-col gap-2 p-2"
	aria-label={t('chat.threads.title')}
	data-testid="thread-list"
>
	<Button
		href="/agents/{agentId}/threads/new"
		variant="outline"
		class="justify-start"
		onclick={() => onnavigate?.()}
	>
		<Plus />{t('chat.newThread')}
	</Button>
	<div class="relative">
		<Search
			class="pointer-events-none absolute top-1/2 left-2.5 size-4 -translate-y-1/2 text-muted-foreground"
		/>
		<Input
			bind:value={query}
			type="search"
			class="pl-8"
			placeholder={t('chat.threads.search')}
			aria-label={t('chat.threads.search')}
		/>
	</div>
	<div class="relative min-h-0 flex-1 overflow-y-auto">
		{#if threads.isPending}
			<div class="flex justify-center py-4 text-muted-foreground">
				<LoaderCircle class="size-4 animate-spin" />
			</div>
		{:else if threads.isError}
			<p role="alert" class="px-2 text-sm text-destructive">{threads.error?.message}</p>
		{:else if filtered.length === 0 && joined.length === 0}
			<p class="px-2 py-4 text-center text-sm text-muted-foreground">
				{query
					? t('chat.threads.noMatch')
					: archived
						? t('chat.threads.noArchived')
						: t('chat.threads.empty')}
			</p>
		{:else}
			{#if pinned.length}
				<h3
					class="flex items-center gap-1 px-2 pt-1 pb-0.5 text-xs font-medium text-muted-foreground"
				>
					<Pin class="size-3" />{t('chat.threads.pinned')}
				</h3>
				<ul data-testid="pinned-threads">
					{#each pinned as thread (thread.id)}{@render item(thread)}{/each}
				</ul>
			{/if}
			{#if recent.length}
				<h3 class="px-2 pt-2 pb-0.5 text-xs font-medium text-muted-foreground">
					{archived ? t('chat.threads.archived') : t('chat.threads.recent')}
				</h3>
				<ul data-testid="recent-threads">
					{#each recent as thread (thread.id)}{@render item(thread)}{/each}
				</ul>
			{/if}
			{#if joined.length}
				<h3
					class="flex items-center gap-1 px-2 pt-2 pb-0.5 text-xs font-medium text-muted-foreground"
				>
					<Users class="size-3" />{t('chat.threads.joined')}
				</h3>
				<ul data-testid="joined-threads">
					{#each joined as thread (thread.id)}
						{@const host = agentOf(thread.agentId)}
						<li>
							<a
								href="/agents/{thread.agentId}/threads/{thread.id}"
								class="flex items-center gap-2 rounded-md px-2 py-1.5 text-sm hover:bg-muted"
								onclick={() => onnavigate?.()}
								data-testid="joined-thread"
								data-thread={thread.id}
							>
								<AgentAvatar
									seed={host?.appearance.avatarSeed}
									agentId={thread.agentId}
									size={20}
									mode="static"
									class="shrink-0"
								/>
								<span class="flex min-w-0 flex-col">
									<span class="truncate">{titleOf(thread)}</span>
									<span class="truncate text-xs text-muted-foreground">
										{host?.name ?? ''} · {ago(thread.lastEntryAt ?? thread.createdAt)}
									</span>
								</span>
							</a>
						</li>
					{/each}
				</ul>
			{/if}
		{/if}
	</div>
	<label class="flex items-center gap-2 px-2 text-xs text-muted-foreground">
		<input type="checkbox" class="accent-primary" bind:checked={archived} />
		<Archive class="size-3.5" />{t('chat.threads.showArchived')}
	</label>
</nav>
