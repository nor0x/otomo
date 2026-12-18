<script lang="ts">
	import { formatDateTime } from '#lib/i18n/format.ts';
	import { CircleCheck, CircleX } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import {
		cancelTask,
		listOpenTasks,
		queryKeys,
		taskWait,
		type DurableTask
	} from '#lib/api/diagnostics.ts';
	import { t } from '#lib/i18n/t.ts';

	/** Settings → Diagnostics → Tasks (spec 07 §7): open durable tasks, refreshed every few seconds. */
	const queryClient = useQueryClient();
	const tasks = createQuery(() => ({
		queryKey: queryKeys.tasks,
		queryFn: listOpenTasks,
		refetchInterval: 5000
	}));

	let cancelling = $state<DurableTask | null>(null);
	let confirmOpen = $state(false);

	function askCancel(task: DurableTask) {
		cancelling = task;
		confirmOpen = true;
	}

	async function confirmCancel() {
		if (!cancelling) return;
		const task = cancelling;
		confirmOpen = false;
		try {
			await cancelTask(task.id);
			toast.success(t('diagnostics.tasks.cancelRequested'));
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		}
		await queryClient.invalidateQueries({ queryKey: queryKeys.tasks });
	}

	function waitLabel(task: DurableTask): string {
		const wait = taskWait(task);
		switch (wait.kind) {
			case 'until':
				return t('diagnostics.tasks.wait.until', { time: formatDateTime(wait.at) });
			default:
				return t(`diagnostics.tasks.wait.${wait.kind}`);
		}
	}
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="diagnostics-tasks">
	<div class="flex flex-col gap-1">
		<h2 class="text-base font-semibold">{t('diagnostics.tasks.title')}</h2>
		<p class="text-sm text-muted-foreground">{t('diagnostics.tasks.description')}</p>
	</div>

	{#if tasks.isError}
		<p role="alert" class="text-sm text-destructive">{tasks.error?.message}</p>
	{:else if tasks.isSuccess && tasks.data.length === 0}
		<EmptyState icon={CircleCheck} title={t('diagnostics.tasks.empty')} />
	{:else if tasks.data}
		<div class="overflow-x-auto rounded-md border">
			<table class="w-full text-sm">
				<thead class="bg-muted/50 text-left text-xs text-muted-foreground">
					<tr>
						<th class="px-3 py-2 font-medium">{t('diagnostics.tasks.kind')}</th>
						<th class="px-3 py-2 font-medium">{t('diagnostics.tasks.status')}</th>
						<th class="px-3 py-2 font-medium">{t('diagnostics.tasks.phase')}</th>
						<th class="px-3 py-2 font-medium">{t('diagnostics.tasks.waiting')}</th>
						<th class="px-3 py-2 font-medium">{t('diagnostics.tasks.restarts')}</th>
						<th class="px-3 py-2"><span class="sr-only">{t('diagnostics.tasks.actions')}</span></th>
					</tr>
				</thead>
				<tbody class="divide-y">
					{#each tasks.data as task (task.id)}
						<tr data-testid="task-row">
							<td class="px-3 py-2">
								<div class="font-medium">{task.kind}</div>
								<div class="font-mono text-xs text-muted-foreground">{task.id}</div>
							</td>
							<td class="px-3 py-2">{task.status}</td>
							<td class="px-3 py-2 font-mono text-xs">{task.phase}</td>
							<td class="px-3 py-2">
								{waitLabel(task)}
								{#if task.errorMessage}
									<div class="text-xs text-destructive">{task.errorMessage}</div>
								{/if}
							</td>
							<td class="px-3 py-2 tabular-nums">{task.restartCount}</td>
							<td class="px-3 py-2 text-right">
								<Button
									variant="ghost"
									size="sm"
									disabled={task.cancelRequested}
									aria-label={`${t('diagnostics.tasks.cancel')} ${task.kind} ${task.id}`}
									onclick={() => askCancel(task)}
								>
									<CircleX />{t('diagnostics.tasks.cancel')}
								</Button>
							</td>
						</tr>
					{/each}
				</tbody>
			</table>
		</div>
	{/if}
</Card>

<Dialog bind:open={confirmOpen} title={t('diagnostics.tasks.cancel')}>
	<div class="flex flex-col gap-4 p-5">
		<p class="text-sm">
			{t('diagnostics.tasks.cancelConfirm', { kind: cancelling?.kind ?? '' })}
		</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (confirmOpen = false)}>
				{t('diagnostics.tasks.keep')}
			</Button>
			<Button variant="destructive" onclick={confirmCancel}>{t('diagnostics.tasks.cancel')}</Button>
		</div>
	</div>
</Dialog>
