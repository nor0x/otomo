<script lang="ts">
	import { useQueryClient } from '@tanstack/svelte-query';
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import JobForm from '#lib/components/jobs/job-form.svelte';
	import { jobQueryKeys, type JobWithEtag } from '#lib/api/jobs.ts';
	import { t } from '#lib/i18n/t.ts';

	// A new job; triggers are added in the editor it opens next (spec 16 §7).

	const queryClient = useQueryClient();
	const agentId = $derived(page.url.searchParams.get('agentId') ?? '');

	async function created(result: JobWithEtag) {
		queryClient.setQueryData(jobQueryKeys.detail(result.job.id), result);
		await queryClient.invalidateQueries({ queryKey: jobQueryKeys.all });
		await goto(`/jobs/${result.job.id}`);
	}
</script>

<PageHeader title={t('jobs.new')} />

<div class="mx-auto flex max-w-4xl flex-col gap-4 p-4 sm:p-6">
	<a href="/jobs" class="text-sm text-muted-foreground hover:text-foreground">← {t('nav.jobs')}</a>
	{#key agentId}
		<JobForm {agentId} onsaved={created} />
	{/key}
</div>
