<script lang="ts">
	import { CalendarClock } from '@lucide/svelte';
	import type { JobNextRun } from '#lib/api/workspace.ts';
	import Card from '#lib/components/ui/card.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { dateTimeFormat, ago } from '#lib/i18n/format.ts';
	import type { LiveAgent } from './live-agents.svelte.ts';

	// Upcoming jobs on the overview (spec 17 §7): the next scheduled job runs of the workspace.

	let { jobs, agents, title }: { jobs: JobNextRun[]; agents: LiveAgent[]; title?: string } =
		$props();
	const headingId = $props.id();

	const names = $derived(new Map(agents.map((a) => [a.id, a.name])));
	const format = dateTimeFormat({ dateStyle: 'medium', timeStyle: 'short' });
</script>

<section aria-labelledby={headingId} class="flex flex-col gap-3">
	<h2 id={headingId} class="flex min-h-8 items-center text-sm font-semibold">
		{title || t('overview.upcomingJobs')}
	</h2>
	<Card class="p-1" data-testid="upcoming-jobs">
		{#if !jobs.length}
			<p class="p-3 text-sm text-muted-foreground">{t('overview.noUpcomingJobs')}</p>
		{:else}
			<ul class="flex flex-col">
				{#each jobs as job (job.triggerId + job.nextFireAt)}
					<li>
						<a
							href="/jobs/{job.jobId}"
							class="flex items-center gap-3 rounded-md px-3 py-2 hover:bg-muted/50"
							data-testid="upcoming-job"
						>
							<CalendarClock class="size-4 shrink-0 text-muted-foreground" />
							<div class="flex min-w-0 flex-1 flex-col">
								<span class="truncate text-sm font-medium">{job.jobName}</span>
								<span class="truncate text-xs text-muted-foreground">
									{names.get(job.agentId) ?? ''}
								</span>
							</div>
							<time
								class="shrink-0 text-right text-xs text-muted-foreground"
								datetime={job.nextFireAt}
								title={format.format(new Date(job.nextFireAt))}
							>
								{ago(job.nextFireAt)}
							</time>
						</a>
					</li>
				{/each}
			</ul>
		{/if}
	</Card>
</section>
