<script lang="ts">
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { intOption, stringOption } from '#lib/home/block-context.ts';
	import { useHomeData } from '#lib/home/data.svelte.ts';
	import { findAgent } from '#lib/home/intents.ts';
	import { ago } from '#lib/i18n/format.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// `threads` (spec 26 §5.4): recent threads as a list, or as kanban columns by state.

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const home = useHomeData(['threads', 'agents']);
	const view = $derived(stringOption(options, 'view') === 'kanban' ? 'kanban' : 'list');
	const limit = $derived(intOption(options, 'limit', 10, 1, 50));
	const threads = $derived.by(() => {
		const agent = options.agent ? findAgent(home.data.agents, options.agent) : undefined;
		const all = home.data.threads?.recent ?? [];
		return (options.agent ? all.filter((th) => th.agentId === agent?.id) : all).slice(0, limit);
	});
	const columns = ['waiting', 'running', 'idle', 'failed'] as const;
	const agentOf = (id: string) => home.data.agents?.find((a) => a.id === id);
</script>

{#snippet card(thread: (typeof threads)[number])}
	{@const agent = agentOf(thread.agentId)}
	<a
		href="/agents/{thread.agentId}/threads/{thread.id}"
		class="flex items-center gap-2 rounded-md p-1.5 hover:bg-accent/50"
		data-testid="home-thread"
		data-state={thread.state}
	>
		{#if agent}<AgentAvatar
				seed={agent.avatarSeed}
				agentId={agent.id}
				size={24}
				mode="static"
			/>{/if}
		<span class="flex min-w-0 flex-col">
			<span class="truncate text-sm">{thread.title || t('home.threads.untitled')}</span>
			<span class="text-xs text-muted-foreground">
				{t(`home.threads.state.${thread.state}` as MessageKey)} · {ago(thread.updatedAt)}
			</span>
		</span>
	</a>
{/snippet}

{#if !home.data.threads}
	<BlockNote kind="loading">{t('common.loading')}</BlockNote>
{:else if threads.length === 0}
	<BlockNote>{t('home.threads.none')}</BlockNote>
{:else if view === 'kanban'}
	<div class="grid grid-cols-2 gap-3 md:grid-cols-4" data-testid="home-threads" data-view="kanban">
		{#each columns as column (column)}
			<section class="flex flex-col gap-1" data-column={column}>
				<h3 class="text-xs font-semibold text-muted-foreground uppercase">
					{t(`home.threads.state.${column}` as MessageKey)}
				</h3>
				{#each threads.filter((th) => th.state === column) as thread (thread.id)}
					{@render card(thread)}
				{/each}
			</section>
		{/each}
	</div>
{:else}
	<ul class="flex flex-col" data-testid="home-threads" data-view="list">
		{#each threads as thread (thread.id)}<li>{@render card(thread)}</li>{/each}
	</ul>
{/if}
