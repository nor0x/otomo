<script lang="ts">
	import { formatTime } from '#lib/i18n/format.ts';
	import { ExternalLink, ListTree } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import Button from '#lib/components/ui/button.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import RunTraceView from './run-trace-view.svelte';
	import { shell } from '#lib/state/shell.svelte.ts';
	import { isRunOpen, listThreadRuns, traceQueryKeys, tracePollMs } from '#lib/api/trace.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';

	// The chat's Trace tab in the right panel (spec 18 §7): the thread's runs, newest first, and the trace of the one
	// picked (the newest by default; `runId` opens a given run).

	let {
		agentId,
		threadId,
		runId = null
	}: { agentId: string; threadId: string | null; runId?: string | null } = $props();

	const select =
		'h-9 min-w-0 flex-1 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';

	const runs = createQuery(() => ({
		queryKey: traceQueryKeys.threadRuns(agentId, threadId ?? ''),
		queryFn: () => listThreadRuns(agentId, threadId ?? ''),
		enabled: !!threadId,
		// A new message starts a new run; while one is open the list follows it.
		refetchInterval: (query: { state: { data?: { status: string }[] } }) =>
			query.state.data?.some((r) => isRunOpen(r.status as never)) ? tracePollMs : 10_000
	}));

	// The run picked in the list; follows `runId` when the panel is opened for another run.
	let picked = $derived<string | null>(runId);
	const selected = $derived(picked ?? runs.data?.[0]?.id ?? null);
</script>

<div class="flex h-full min-h-0 flex-col gap-3 overflow-auto" data-testid="trace-panel">
	{#if !threadId}
		<EmptyState icon={ListTree} title={t('trace.panel.noThread')} />
	{:else if runs.isError}
		<p role="alert" class="text-sm text-destructive">{runs.error?.message}</p>
	{:else if runs.isSuccess && runs.data.length === 0}
		<EmptyState icon={ListTree} title={t('trace.panel.noRuns')} />
	{:else if runs.data && selected}
		<div class="flex items-center gap-2">
			<select
				class={select}
				aria-label={t('trace.panel.run')}
				value={selected}
				onchange={(e) => (picked = e.currentTarget.value)}
				data-testid="trace-run-picker"
			>
				{#each runs.data as run, i (run.id)}
					<option value={run.id}>
						{t('trace.panel.runOption', {
							n: runs.data.length - i,
							time: formatTime(run.createdAt),
							status: t(`trace.status.${run.status}` as MessageKey)
						})}
					</option>
				{/each}
			</select>
			<Button
				variant="ghost"
				size="icon"
				href="/runs/{selected}"
				onclick={() => (shell.rightPanelOpen = false)}
				aria-label={t('trace.panel.openPage')}
				title={t('trace.panel.openPage')}
			>
				<ExternalLink />
			</Button>
		</div>
		{#key selected}
			<RunTraceView runId={selected} compact />
		{/key}
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</div>
