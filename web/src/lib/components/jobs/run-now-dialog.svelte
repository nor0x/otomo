<script lang="ts">
	import { toast } from 'svelte-sonner';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import FormField from '#lib/components/common/form-field.svelte';
	import { runJob, type Job } from '#lib/api/jobs.ts';
	import { t } from '#lib/i18n/t.ts';

	// "Run now" (spec 16 §7): a form for the template's run variables, then a manual run. One request ID per opening
	// keeps a double click from starting two runs.

	let {
		open = $bindable(false),
		job,
		onstarted
	}: { open?: boolean; job: Job; onstarted: (jobRunId: string) => void } = $props();

	let values = $state<Record<string, string>>({});
	let requestId = $state('');
	let busy = $state(false);

	$effect(() => {
		if (open) {
			requestId = crypto.randomUUID();
			values = Object.fromEntries(job.runVariables.map((name) => [name, '']));
		}
	});

	async function start(event: SubmitEvent) {
		event.preventDefault();
		busy = true;
		try {
			const started = await runJob(job.id, requestId, values);
			open = false;
			toast.success(
				started.status === 'Skipped'
					? t('jobs.run.skipped')
					: t('jobs.run.started', { name: job.name })
			);
			onstarted(started.jobRunId);
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		} finally {
			busy = false;
		}
	}
</script>

<Dialog bind:open title={t('jobs.run.title', { name: job.name })}>
	<form class="flex flex-col gap-4 p-5" onsubmit={start} data-testid="run-now-dialog">
		<h2 class="text-base font-semibold">{t('jobs.run.title', { name: job.name })}</h2>
		{#if job.runVariables.length}
			<p class="text-sm text-muted-foreground">{t('jobs.run.variablesHelp')}</p>
			{#each job.runVariables as name (name)}
				<FormField id="run-var-{name}" label={name} bind:value={values[name]} autocomplete="off" />
			{/each}
		{:else}
			<p class="text-sm text-muted-foreground">{t('jobs.run.noVariables')}</p>
		{/if}
		{#if !job.enabled}
			<p class="text-sm text-status-waiting">{t('jobs.run.disabled')}</p>
		{/if}
		<div class="flex justify-end gap-2">
			<Button type="button" variant="ghost" onclick={() => (open = false)}>
				{t('common.cancel')}
			</Button>
			<Button type="submit" disabled={busy}>{t('jobs.run.start')}</Button>
		</div>
	</form>
</Dialog>
