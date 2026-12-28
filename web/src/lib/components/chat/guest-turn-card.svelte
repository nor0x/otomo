<script lang="ts">
	import { ArrowUpRight, Square } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { listAgents, queryKeys } from '#lib/api/agents.ts';
	import {
		listInputRequests,
		type ApprovalPayload,
		type QuestionPayload,
		type SecretPayload
	} from '#lib/api/inputs.ts';
	import { cancelRun, threadApi, type GuestTurnPayload } from '#lib/api/threads.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { agentLife } from '#lib/avatars/agent-life.svelte.ts';
	import InputRequestCard from '#lib/components/inputs/input-request-card.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { summarizeArguments } from './chat-items.ts';
	import { formatElapsed } from './format.ts';

	// A guest's turn while it runs (spec 23 §7.6): its living avatar, its current tool, the elapsed time, Stop, a link to
	// its thread, and its pending approvals and questions inline. The guest's message replaces the card when it arrives.

	let { payload }: { payload: GuestTurnPayload } = $props();

	const hub = useHub();
	const queryClient = useQueryClient();
	const agents = createQuery(() => ({
		queryKey: queryKeys.agents(false),
		queryFn: () => listAgents(false)
	}));
	const guest = $derived(agents.data?.find((a) => a.id === payload.guestAgentId) ?? null);
	const runKey = $derived(['run', payload.guestRunId]);
	const run = createQuery(() => ({
		queryKey: runKey,
		queryFn: () => threadApi.getRun(payload.guestRunId),
		refetchOnMount: 'always' as const
	}));
	const inputsKey = $derived(['input-requests', 'Pending', 'thread', payload.guestThreadId]);
	const inputs = createQuery(() => ({
		queryKey: inputsKey,
		queryFn: () =>
			listInputRequests({ threadId: payload.guestThreadId, status: 'Pending', limit: 20 }),
		refetchOnMount: 'always' as const
	}));

	// The guest run's topic while the card is on screen: toolCall.status has no tool name, so the run is refetched,
	// also once the topic is confirmed (a tool call that started before then sent its event to no one).
	$effect(() =>
		hub.subscribe([`run:${payload.guestRunId}`], () => {
			void queryClient.invalidateQueries({ queryKey: runKey });
		})
	);
	$effect(() => {
		const refetchRun = (event: { data: { runId?: string } }) => {
			if (event.data.runId === payload.guestRunId)
				void queryClient.invalidateQueries({ queryKey: runKey });
		};
		const refetchInputs = (event: { data: { threadId?: string } }) => {
			if (!event.data.threadId || event.data.threadId === payload.guestThreadId)
				void queryClient.invalidateQueries({ queryKey: inputsKey });
		};
		const offs = [
			hub.on<{ runId?: string }>('toolCall.status', refetchRun),
			hub.on<{ runId?: string }>('run.status', refetchRun),
			hub.on<{ threadId?: string }>('inputRequest.created', refetchInputs),
			hub.on<{ threadId?: string }>('inputRequest.resolved', refetchInputs)
		];
		return () => offs.forEach((off) => off());
	});

	let now = $state(Date.now());
	$effect(() => {
		const timer = setInterval(() => (now = Date.now()), 1000);
		return () => clearInterval(timer);
	});

	const name = $derived(guest?.name ?? t('chat.guest.unknown'));
	const activity = $derived.by(() => {
		const data = run.data;
		if (!data || data.status === 'Queued') return t('chat.status.queued');
		const calls = data.toolCalls ?? [];
		if (calls.some((c) => c.status === 'AwaitingApproval'))
			return t('chat.status.waitingForApproval');
		if (data.status === 'WaitingForInput') return t('chat.status.waitingForInput');
		const running = calls.findLast((c) => c.status === 'Running');
		if (running) {
			const summary = summarizeArguments(running.toolName, JSON.stringify(running.arguments ?? {}));
			return summary
				? t('chat.status.runningTool', { tool: running.toolName, summary })
				: t('chat.status.runningToolOnly', { tool: running.toolName });
		}
		return t('chat.status.thinking');
	});
	const elapsed = $derived(
		run.data?.startedAt ? formatElapsed((now - Date.parse(run.data.startedAt)) / 1000) : null
	);
	const pending = $derived(inputs.data?.items ?? []);

	let stopping = $state(false);
	async function stop() {
		stopping = true;
		try {
			await cancelRun(payload.guestRunId);
		} finally {
			stopping = false;
		}
	}
</script>

<div class="flex flex-col gap-2" data-testid="guest-turn" data-agent={payload.guestAgentId}>
	<div class="flex items-center gap-3 rounded-lg border bg-surface p-3 text-sm">
		<AgentAvatar
			seed={guest?.appearance.avatarSeed}
			agentId={payload.guestAgentId}
			size={40}
			expression={guest ? agentLife.expressionOf(guest) : undefined}
			class="shrink-0"
		/>
		<div class="min-w-0 flex-1">
			<p class="font-medium">{t('chat.guest.working', { agent: name })}</p>
			<p class="flex min-w-0 gap-1 text-xs text-muted-foreground" role="status">
				<span class="truncate" data-testid="guest-turn-activity">{activity}</span>
				{#if elapsed}<span class="shrink-0 tabular-nums">· {elapsed}</span>{/if}
			</p>
		</div>
		<a
			href="/agents/{payload.guestAgentId}/threads/{payload.guestThreadId}"
			class="hidden shrink-0 items-center gap-1 text-xs text-muted-foreground hover:text-foreground sm:flex"
		>
			{t('chat.guest.openThread', { agent: name })}<ArrowUpRight class="size-4" />
		</a>
		<Button
			variant="outline"
			size="sm"
			onclick={stop}
			disabled={stopping}
			data-testid="guest-turn-stop"
			aria-label={t('chat.guest.stop', { agent: name })}
		>
			<Square />{t('chat.composer.stop')}
		</Button>
	</div>
	{#each pending as request (request.id)}
		<div class="ml-6">
			<InputRequestCard
				id={request.id}
				payload={request.payload as QuestionPayload | ApprovalPayload | SecretPayload}
				agentName={name}
				onresolved={() => void queryClient.invalidateQueries({ queryKey: inputsKey })}
			/>
		</div>
	{/each}
</div>
