<script lang="ts">
	import { CalendarClock, Plus } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import RunStatusBadge from '#lib/components/jobs/run-status-badge.svelte';
	import { describeTriggers, formatWhen } from '#lib/components/jobs/describe.ts';
	import { listAgents, queryKeys as agentQueryKeys } from '#lib/api/agents.ts';
	import { jobQueryKeys, listJobs, setJobEnabled, type Job } from '#lib/api/jobs.ts';
	import { t } from '#lib/i18n/t.ts';

	// The jobs page (spec 16 §7): agent, triggers in words, next run, last run, enabled toggle, "New job".

	const queryClient = useQueryClient();
	let archived = $state(false);
	const jobs = createQuery(() => ({
		queryKey: jobQueryKeys.list(archived),
		queryFn: () => listJobs({ archived })
	}));
	const agents = createQuery(() => ({
		queryKey: agentQueryKeys.agents(false),
		queryFn: () => listAgents()
	}));
	const agentName = $derived(new Map((agents.data ?? []).map((a) => [a.id, a.name])));

	async function toggle(job: Job, enabled: boolean) {
		try {
			await setJobEnabled(job.id, enabled);
			toast.success(enabled ? t('jobs.enabledToast') : t('jobs.disabledToast'));
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		}
		await queryClient.invalidateQueries({ queryKey: jobQueryKeys.all });
	}
</script>

<PageHeader title={t('nav.jobs')}>
	{#snippet actions()}
		<Button href="/jobs/new"><Plus />{t('jobs.new')}</Button>
	{/snippet}
</PageHeader>

<div class="mx-auto flex max-w-6xl flex-col gap-4 p-4 sm:p-6">
	<label class="flex items-center gap-2 self-end text-sm">
		<input type="checkbox" class="accent-primary" bind:checked={archived} />
		{t('jobs.showArchived')}
	</label>
	{#if jobs.isError}
		<p role="alert" class="text-sm text-destructive">{jobs.error?.message}</p>
	{:else if jobs.isSuccess && jobs.data.length === 0}
		<EmptyState
			icon={CalendarClock}
			title={archived ? t('jobs.emptyArchived') : t('jobs.empty.title')}
			body={archived ? undefined : t('jobs.empty.body')}
		>
			{#if !archived}<Button href="/jobs/new"><Plus />{t('jobs.new')}</Button>{/if}
		</EmptyState>
	{:else if jobs.data}
		<ul class="flex flex-col gap-2">
			{#each jobs.data as job (job.id)}
				<li>
					<Card
						class="flex flex-col gap-2 p-4 sm:flex-row sm:items-center sm:gap-4"
						data-testid="job-row"
					>
						<div class="min-w-0 flex-1">
							<a href="/jobs/{job.id}" class="font-medium hover:underline">{job.name}</a>
							<p class="truncate text-sm text-muted-foreground">
								{agentName.get(job.agentId) ?? '…'} · {describeTriggers(job)}
							</p>
						</div>
						<div class="flex flex-wrap items-center gap-x-4 gap-y-1 text-xs text-muted-foreground">
							<span>{t('jobs.nextRun', { time: formatWhen(job.nextFireAt) })}</span>
							<span class="flex items-center gap-1">
								{t('jobs.lastRun')}
								{#if job.lastRun}<RunStatusBadge status={job.lastRun.status} />{:else}–{/if}
							</span>
							{#if !job.archived}
								<label class="flex items-center gap-1.5 text-foreground">
									<input
										type="checkbox"
										class="accent-primary"
										checked={job.enabled}
										onchange={(e) => toggle(job, e.currentTarget.checked)}
										aria-label={t('jobs.enabledFor', { name: job.name })}
									/>
									{t('jobs.enabled')}
								</label>
							{/if}
						</div>
					</Card>
				</li>
			{/each}
		</ul>
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</div>
