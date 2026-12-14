<script lang="ts">
	import { onDestroy } from 'svelte';
	import { ExternalLink, Square } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createInfiniteQuery, useQueryClient } from '@tanstack/svelte-query';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { formatCost } from '#lib/components/chat/format.ts';
	import { formatDuration } from '#lib/components/chat/chat-items.ts';
	import {
		cancelJobRun,
		isTerminalJobRun,
		jobQueryKeys,
		listJobRuns,
		type Job,
		type JobRun
	} from '#lib/api/jobs.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import RunStatusBadge from './run-status-badge.svelte';
	import { formatWhen } from './describe.ts';

	// Run history (spec 16 §7): status, trigger, start/end, duration, cost, link to the thread.

	let { job }: { job: Job } = $props();

	const queryClient = useQueryClient();
	const runs = createInfiniteQuery(() => ({
		queryKey: jobQueryKeys.runs(job.id),
		queryFn: ({ pageParam }: { pageParam: string | undefined }) => listJobRuns(job.id, pageParam),
		initialPageParam: undefined as string | undefined,
		getNextPageParam: (page: { nextCursor: string | null }) => page.nextCursor ?? undefined,
		// Until the server's event arrives (or without a hub), active runs are polled.
		refetchInterval: (query: { state: { data?: { pages: { items: JobRun[] }[] } } }) =>
			query.state.data?.pages.some((p) => p.items.some((r) => !isTerminalJobRun(r.status)))
				? 3000
				: false
	}));
	const items = $derived(runs.data?.pages.flatMap((p) => p.items) ?? []);

	try {
		const hub = useHub();
		const off = hub.on<{ jobId: string }>('job.run', (event) => {
			if (event.data.jobId !== job.id) return;
			void queryClient.invalidateQueries({ queryKey: jobQueryKeys.runs(job.id) });
			void queryClient.invalidateQueries({ queryKey: jobQueryKeys.detail(job.id) });
		});
		onDestroy(off);
	} catch {
		// no hub outside the app shell (tests)
	}

	async function cancel(run: JobRun) {
		try {
			await cancelJobRun(job.id, run.id);
			toast.success(t('jobs.history.cancelled'));
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		}
		await queryClient.invalidateQueries({ queryKey: jobQueryKeys.runs(job.id) });
	}
</script>

<Card class="flex flex-col gap-3 p-4" data-testid="job-history">
	<h2 class="font-medium">{t('jobs.history.title')}</h2>
	{#if runs.isError}
		<p role="alert" class="text-sm text-destructive">{runs.error?.message}</p>
	{:else if runs.isSuccess && items.length === 0}
		<p class="text-sm text-muted-foreground">{t('jobs.history.empty')}</p>
	{:else}
		<ul class="flex flex-col divide-y">
			{#each items as run (run.id)}
				<li class="flex flex-col gap-1 py-2.5 text-sm" data-testid="job-run" data-id={run.id}>
					<div class="flex flex-wrap items-center gap-x-3 gap-y-1">
						<RunStatusBadge status={run.status} />
						<span>{t(`jobs.triggerKind.${run.triggerKind}` as MessageKey)}</span>
						{#if run.missed}
							<span class="text-xs text-status-waiting">{t('jobs.history.missed')}</span>
						{/if}
						{#if run.attempt > 1}
							<span class="text-xs text-muted-foreground">
								{t('jobs.history.attempt', { attempt: run.attempt })}
							</span>
						{/if}
						<span class="ml-auto flex items-center gap-1">
							{#if !isTerminalJobRun(run.status)}
								<Button size="sm" variant="ghost" onclick={() => cancel(run)}>
									<Square />{t('jobs.history.cancel')}
								</Button>
							{/if}
							{#if run.threadId && run.agentId}
								<Button
									size="sm"
									variant="outline"
									href="/agents/{run.agentId}/threads/{run.threadId}"
									data-testid="job-run-thread"
								>
									<ExternalLink />{t('jobs.history.openThread')}
								</Button>
							{/if}
						</span>
					</div>
					<div class="flex flex-wrap gap-x-4 text-xs text-muted-foreground">
						<span>
							{t('jobs.history.started', { time: formatWhen(run.startedAt ?? run.createdAt) })}
						</span>
						{#if run.completedAt}
							<span>{t('jobs.history.ended', { time: formatWhen(run.completedAt) })}</span>
						{/if}
						{#if run.durationMs !== null}<span>{formatDuration(run.durationMs)}</span>{/if}
						{#if run.costMicroUsd > 0}<span>{formatCost(run.costMicroUsd)}</span>{/if}
					</div>
					{#if run.errorMessage}
						<p class="text-xs text-destructive">{run.errorMessage}</p>
					{/if}
				</li>
			{/each}
		</ul>
		{#if runs.hasNextPage}
			<Button
				variant="outline"
				size="sm"
				class="self-center"
				disabled={runs.isFetchingNextPage}
				onclick={() => runs.fetchNextPage()}
			>
				{t('jobs.history.more')}
			</Button>
		{/if}
	{/if}
</Card>
