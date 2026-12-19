<script lang="ts">
	import { onDestroy } from 'svelte';
	import { ExternalLink, Wrench } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { allEntries, payloadOf } from '#lib/api/threads.ts';
	import { intOption } from '#lib/home/block-context.ts';
	import { useHomeData } from '#lib/home/data.svelte.ts';
	import { findAgent } from '#lib/home/intents.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// `thread` (spec 26 §5.4): a read-only live view of one thread (by `thread`, or an agent's latest with `agent` and
	// `latest`): its last messages, tool calls as a count, and its state. "Open" goes to the chat.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const home = useHomeData(['threads', 'agents']);
	const hub = useHub();
	const queryClient = useQueryClient();
	const max = $derived(intOption(options, 'maxMessages', 6, 1, 100));
	const thread = $derived.by(() => {
		const recent = home.data.threads?.recent ?? [];
		if (typeof options.thread === 'string') return recent.find((th) => th.id === options.thread);
		const agent = findAgent(home.data.agents, options.agent);
		return agent ? recent.find((th) => th.agentId === agent.id) : undefined;
	});
	const entries = createQuery(() => ({
		queryKey: ['home', 'thread', thread?.id ?? ''],
		queryFn: () => allEntries(thread!.id),
		enabled: !!thread
	}));
	const messages = $derived.by(() => {
		const out: { id: string; role: 'user' | 'assistant'; text: string; tools: number }[] = [];
		for (const entry of entries.data ?? []) {
			const user = payloadOf(entry, 'user.message');
			const assistant = payloadOf(entry, 'assistant.message');
			if (user) out.push({ id: entry.id, role: 'user', text: user.text, tools: 0 });
			else if (assistant && (assistant.text || assistant.toolCalls.length))
				out.push({
					id: entry.id,
					role: 'assistant',
					text: assistant.text,
					tools: assistant.toolCalls.length
				});
		}
		return out.slice(-max);
	});
	const off = hub.on<{ threadId?: string }>('thread.updated', (event) => {
		if (thread && event.data.threadId === thread.id)
			void queryClient.invalidateQueries({ queryKey: ['home', 'thread', thread.id] });
	});
	onDestroy(off);
	$effect(() => {
		// The thread's state changes (a run ends) also bring new messages.
		void thread?.state;
		void thread?.updatedAt;
		if (thread) void queryClient.invalidateQueries({ queryKey: ['home', 'thread', thread.id] });
	});
</script>

{#if !home.data.threads}
	<BlockNote kind="loading">{t('common.loading')}</BlockNote>
{:else if !thread}
	<BlockNote kind="notFound">{t('home.thread.notFound')}</BlockNote>
{:else}
	<div class="flex min-h-0 flex-col gap-2" data-testid="home-thread-view" data-state={thread.state}>
		<header class="flex items-center justify-between gap-2">
			<span class="truncate text-sm font-medium">{thread.title || t('home.threads.untitled')}</span>
			<a
				href="/agents/{thread.agentId}/threads/{thread.id}"
				class="flex shrink-0 items-center gap-1 text-xs underline"
			>
				<ExternalLink class="size-3" />{t('home.thread.open')}
			</a>
		</header>
		<ol class="flex flex-col gap-1.5 text-sm">
			{#each messages as message (message.id)}
				<li
					class={message.role === 'user' ? 'self-end rounded-md bg-muted px-2 py-1' : ''}
					data-role={message.role}
				>
					{#if message.text}<p class="line-clamp-4 whitespace-pre-wrap">{message.text}</p>{/if}
					{#if message.tools}
						<span class="flex items-center gap-1 text-xs text-muted-foreground">
							<Wrench class="size-3" />{t('home.thread.tools', { count: message.tools })}
						</span>
					{/if}
				</li>
			{/each}
		</ol>
		<p class="text-xs text-muted-foreground" data-testid="home-thread-status">
			{t(`home.threads.state.${thread.state}` as MessageKey)}
		</p>
	</div>
{/if}
