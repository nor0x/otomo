<script lang="ts">
	import { Plus } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import Button from '#lib/components/ui/button.svelte';
	import RunStatusBadge from '#lib/components/jobs/run-status-badge.svelte';
	import { describeTriggers, formatWhen } from '#lib/components/jobs/describe.ts';
	import { jobQueryKeys, listJobs } from '#lib/api/jobs.ts';
	import { t } from '#lib/i18n/t.ts';

	// Agent → Jobs (spec 16 §7: the agent page shows its jobs). Jobs are edited on their own page.

	let { agentId }: { agentId: string } = $props();

	const jobs = createQuery(() => ({
		queryKey: jobQueryKeys.list(false, agentId),
		queryFn: () => listJobs({ agentId })
	}));
</script>

<div class="flex flex-col gap-4" data-testid="section-jobs">
	<div class="flex flex-wrap items-center justify-between gap-2">
		<p class="text-sm text-muted-foreground">{t('agents.jobs.help')}</p>
		<Button size="sm" href="/jobs/new?agentId={agentId}"><Plus />{t('jobs.new')}</Button>
	</div>
	{#if jobs.isError}
		<p role="alert" class="text-sm text-destructive">{jobs.error?.message}</p>
	{:else if jobs.isSuccess && jobs.data.length === 0}
		<p class="text-sm text-muted-foreground">{t('agents.jobs.empty')}</p>
	{:else if jobs.data}
		<ul class="flex flex-col divide-y rounded-md border">
			{#each jobs.data as job (job.id)}
				<li class="flex flex-col gap-1 p-3 sm:flex-row sm:items-center sm:gap-4">
					<div class="min-w-0 flex-1">
						<a href="/jobs/{job.id}" class="text-sm font-medium hover:underline">{job.name}</a>
						<p class="truncate text-xs text-muted-foreground">{describeTriggers(job)}</p>
					</div>
					<div class="flex items-center gap-3 text-xs text-muted-foreground">
						{#if !job.enabled}<span>{t('jobs.disabled')}</span>{/if}
						<span>{t('jobs.nextRun', { time: formatWhen(job.nextFireAt) })}</span>
						{#if job.lastRun}<RunStatusBadge status={job.lastRun.status} />{/if}
					</div>
				</li>
			{/each}
		</ul>
	{/if}
</div>
