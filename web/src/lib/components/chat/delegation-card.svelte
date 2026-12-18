<script lang="ts">
	import { ArrowUpRight, Network } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import { threadApi, type DelegationPayload } from '#lib/api/threads.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';

	// A delegation entry (spec 17 §7): which agent got the task, its run's live status, and a link to the child thread.

	let { payload }: { payload: DelegationPayload } = $props();

	const hub = useHub();
	const queryClient = useQueryClient();
	const agents = createQuery(() => ({
		queryKey: queryKeys.agents(false),
		queryFn: () => listAgents(false)
	}));
	const child = $derived(agents.data?.find((a) => a.id === payload.childAgentId) ?? null);
	const runKey = $derived(['run', payload.childRunId]);
	const run = createQuery(() => ({
		queryKey: runKey,
		queryFn: () => threadApi.getRun(payload.childRunId),
		// Events only reach a mounted card: coming back to the thread must not show a stale status.
		refetchOnMount: 'always' as const
	}));

	$effect(() =>
		hub.on<{ runId: string }>('run.status', (event) => {
			if (event.data.runId === payload.childRunId) {
				void queryClient.invalidateQueries({ queryKey: runKey });
			}
		})
	);
</script>

<a
	href="/agents/{payload.childAgentId}/threads/{payload.childThreadId}"
	class="group flex items-start gap-3 rounded-lg border bg-surface p-3 text-sm hover:bg-muted/50"
	data-testid="delegation-card"
	data-status={run.data?.status ?? ''}
>
	{#if child}
		<AgentAvatar seed={child.appearance.avatarSeed} agentId={child.id} size={28} />
	{:else}
		<Network class="mt-0.5 size-4 shrink-0 text-muted-foreground" />
	{/if}
	<div class="min-w-0 flex-1">
		<p class="flex flex-wrap items-center gap-x-2 font-medium">
			<span class="truncate">
				{t('chat.delegation.title', { agent: child?.name ?? t('chat.delegation.otherAgent') })}
			</span>
			<span class="text-xs font-normal text-muted-foreground">
				{payload.mode === 'Wait' ? t('chat.delegation.wait') : t('chat.delegation.async')}
				{#if run.data}· {t(`overview.runStatus.${run.data.status}`)}{/if}
			</span>
		</p>
		{#if payload.task}
			<p class="line-clamp-2 text-xs break-words text-muted-foreground">{payload.task}</p>
		{/if}
	</div>
	<span
		class="flex shrink-0 items-center gap-1 text-xs text-muted-foreground group-hover:text-foreground"
	>
		<span class="hidden sm:inline">{t('chat.delegation.open')}</span>
		<ArrowUpRight class="size-4" />
	</span>
</a>
