<script lang="ts">
	import { CalendarX, ExternalLink } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { ApiError } from '#lib/api/errors.ts';
	import { getJob, jobQueryKeys, listJobRuns } from '#lib/api/jobs.ts';
	import RunStatusBadge from '#lib/components/jobs/run-status-badge.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { ago } from '#lib/i18n/format.ts';
	import WidgetSection from './widget-section.svelte';

	// The last runs of one job (spec 20 §4.1, spec 16), refreshed by `job.run` events.

	let { title, jobId, count = 5 }: { title?: string; jobId: string; count?: number } = $props();

	const queryClient = useQueryClient();
	const hub = useHub();
	const notFound = (error: unknown) => error instanceof ApiError && error.status === 404;
	const job = createQuery(() => ({
		queryKey: jobQueryKeys.detail(jobId),
		queryFn: () => getJob(jobId),
		retry: (n, error) => !notFound(error) && n < 2
	}));
	const runs = createQuery(() => ({
		queryKey: jobQueryKeys.runs(jobId),
		queryFn: () => listJobRuns(jobId),
		enabled: !job.isError
	}));
	const shown = $derived(runs.data?.items.slice(0, count) ?? []);

	$effect(() => {
		const id = jobId;
		const refetch = () => void queryClient.invalidateQueries({ queryKey: jobQueryKeys.runs(id) });
		const offs = [hub.on('job.run', refetch), hub.onResynced(refetch)];
		return () => offs.forEach((off) => off());
	});
</script>

<WidgetSection
	title={title || job.data?.job.name || t('layout.widget.jobStatus')}
	href={job.isError ? undefined : `/jobs/${jobId}`}
>
	<Card class="flex-1 p-1" data-testid="job-status-widget" data-job={jobId}>
		{#if notFound(job.error)}
			<p class="flex items-center gap-2 p-3 text-sm text-muted-foreground">
				<CalendarX class="size-4" />{t('layout.jobStatus.missing')}
			</p>
		{:else if job.isError}
			<p role="alert" class="p-3 text-sm text-destructive">{job.error?.message}</p>
		{:else if runs.data && shown.length === 0}
			<p class="p-3 text-sm text-muted-foreground">{t('jobs.history.empty')}</p>
		{:else if runs.data}
			<ul class="flex flex-col">
				{#each shown as run (run.id)}
					<li class="flex items-center gap-3 rounded-md px-3 py-2" data-testid="job-status-run">
						<RunStatusBadge status={run.status} />
						<span class="min-w-0 flex-1 truncate text-xs text-muted-foreground">
							{ago(run.startedAt ?? run.createdAt)}
						</span>
						{#if run.threadId && run.agentId}
							<a
								href="/agents/{run.agentId}/threads/{run.threadId}"
								class="rounded p-1 text-muted-foreground hover:bg-muted hover:text-foreground"
								aria-label={t('jobs.history.openThread')}
								title={t('jobs.history.openThread')}
							>
								<ExternalLink class="size-4" />
							</a>
						{/if}
					</li>
				{/each}
			</ul>
		{:else}
			<p class="p-3 text-sm text-muted-foreground">{t('common.loading')}</p>
		{/if}
	</Card>
</WidgetSection>
