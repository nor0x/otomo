<script lang="ts">
	import { Archive, ArchiveRestore, EllipsisVertical, Play, Trash2 } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Menu from '#lib/components/ui/menu.svelte';
	import JobForm from '#lib/components/jobs/job-form.svelte';
	import TriggerList from '#lib/components/jobs/trigger-list.svelte';
	import RunHistory from '#lib/components/jobs/run-history.svelte';
	import RunNowDialog from '#lib/components/jobs/run-now-dialog.svelte';
	import {
		archiveJob,
		deleteJob,
		getJob,
		jobQueryKeys,
		setJobEnabled,
		type JobWithEtag
	} from '#lib/api/jobs.ts';
	import { t } from '#lib/i18n/t.ts';

	// The job editor (spec 16 §7): settings, triggers, run now, run history.

	const queryClient = useQueryClient();
	const id = $derived(page.params.jobId ?? '');
	const job = createQuery(() => ({ queryKey: jobQueryKeys.detail(id), queryFn: () => getJob(id) }));

	let runOpen = $state(false);
	let deleteOpen = $state(false);
	let busy = $state(false);

	async function refresh() {
		await queryClient.invalidateQueries({ queryKey: jobQueryKeys.detail(id) });
		await queryClient.invalidateQueries({ queryKey: jobQueryKeys.all, exact: false });
	}

	async function saved(result: JobWithEtag) {
		queryClient.setQueryData(jobQueryKeys.detail(id), result);
		await queryClient.invalidateQueries({ queryKey: ['jobs', 'list'] });
	}

	async function act(action: () => Promise<unknown>, done: string) {
		busy = true;
		try {
			await action();
			toast.success(done);
			await refresh();
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		} finally {
			busy = false;
		}
	}

	async function remove() {
		deleteOpen = false;
		busy = true;
		try {
			await deleteJob(id);
			toast.success(t('jobs.deleted'));
			await queryClient.invalidateQueries({ queryKey: ['jobs', 'list'] });
			await goto('/jobs');
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		} finally {
			busy = false;
		}
	}
</script>

<PageHeader title={job.data?.job.name ?? t('nav.jobs')}>
	{#snippet actions()}
		{#if job.data}
			{@const current = job.data.job}
			<div class="flex items-center gap-2">
				{#if !current.archived}
					<label class="hidden items-center gap-1.5 text-sm sm:flex">
						<input
							type="checkbox"
							class="accent-primary"
							checked={current.enabled}
							disabled={busy}
							onchange={(e) => {
								const enabled = e.currentTarget.checked;
								void act(
									() => setJobEnabled(id, enabled),
									enabled ? t('jobs.enabledToast') : t('jobs.disabledToast')
								);
							}}
						/>
						{t('jobs.enabled')}
					</label>
					<Button onclick={() => (runOpen = true)} data-testid="job-run-now">
						<Play />{t('jobs.run.open')}
					</Button>
				{/if}
				<Menu
					items={[
						current.archived
							? {
									label: t('jobs.unarchive'),
									icon: ArchiveRestore,
									onselect: () => act(() => archiveJob(id, false), t('jobs.unarchived'))
								}
							: {
									label: t('jobs.archive'),
									icon: Archive,
									onselect: () => act(() => archiveJob(id, true), t('jobs.archived'))
								},
						{
							label: t('jobs.delete'),
							icon: Trash2,
							destructive: true,
							onselect: () => (deleteOpen = true)
						}
					]}
				>
					{#snippet trigger({ props })}
						<Button {...props} variant="ghost" size="icon" aria-label={t('jobs.more')}>
							<EllipsisVertical />
						</Button>
					{/snippet}
				</Menu>
			</div>
		{/if}
	{/snippet}
</PageHeader>

<div class="mx-auto flex max-w-4xl flex-col gap-4 p-4 sm:p-6">
	<a href="/jobs" class="text-sm text-muted-foreground hover:text-foreground">← {t('nav.jobs')}</a>
	{#if job.isError}
		<p role="alert" class="text-sm text-destructive">{job.error?.message}</p>
	{:else if job.data}
		{@const current = job.data.job}
		{#if current.archived}
			<p class="rounded-md border p-3 text-sm text-muted-foreground">{t('jobs.archivedNote')}</p>
		{:else if !current.enabled}
			<p class="rounded-md border p-3 text-sm text-muted-foreground">{t('jobs.disabledNote')}</p>
		{/if}
		{#key `${current.id}:${job.data.etag}`}
			<JobForm initial={job.data} onsaved={saved} />
		{/key}
		<TriggerList job={current} onchanged={refresh} />
		<RunHistory job={current} />
		<RunNowDialog bind:open={runOpen} job={current} onstarted={() => refresh()} />
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</div>

<Dialog bind:open={deleteOpen} title={t('jobs.deleteTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('jobs.deleteTitle')}</h2>
		<p class="text-sm">{t('jobs.deleteBody', { name: job.data?.job.name ?? '' })}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (deleteOpen = false)}>{t('common.cancel')}</Button>
			<Button variant="destructive" disabled={busy} onclick={remove}>{t('jobs.delete')}</Button>
		</div>
	</div>
</Dialog>
