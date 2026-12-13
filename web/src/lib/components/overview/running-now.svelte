<script lang="ts">
	import { Square } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery } from '@tanstack/svelte-query';
	import { api, unwrap } from '#lib/api/client.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import { cancelRun, isTerminalRun, type Run } from '#lib/api/threads.ts';
	import AgentAvatar from '#lib/components/agents/agent-avatar.svelte';
	import { formatElapsed } from '#lib/components/chat/format.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { t } from '#lib/i18n/t.ts';
	import type { LiveAgent } from './live-agents.svelte.ts';

	// "Running now" on the overview (D18; becomes the `runningNow` widget with spec 20): the runs of every
	// agent that has active runs, refetched when run or agent status changes.

	let { agents, version }: { agents: LiveAgent[]; version: number } = $props();

	const active = $derived(agents.filter((a) => a.activeRunCount > 0));
	const byId = $derived(new Map(agents.map((a) => [a.id, a])));

	const runs = createQuery(() => ({
		queryKey: ['running-now', active.map((a) => a.id).join(','), version],
		queryFn: async (): Promise<Run[]> => {
			const pages = await Promise.all(
				active.map((agent) =>
					unwrap(
						api.GET('/api/agents/{agentId}/runs', {
							params: { path: { agentId: agent.id }, query: { limit: 20 } }
						})
					)
				)
			);
			return pages
				.flatMap((page) => page.items)
				.filter((run) => !isTerminalRun(run.status))
				.sort((a, b) => a.createdAt.localeCompare(b.createdAt));
		},
		placeholderData: (previous: Run[] | undefined) => previous
	}));

	let now = $state(Date.now());
	$effect(() => {
		const timer = setInterval(() => (now = Date.now()), 1000);
		return () => clearInterval(timer);
	});

	async function stop(run: Run) {
		try {
			await cancelRun(run.id);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('chat.composer.stopFailed'));
		}
	}
</script>

<section aria-labelledby="overview-running" class="flex flex-col gap-3">
	<h2 id="overview-running" class="flex min-h-8 items-center text-sm font-semibold">
		{t('overview.runningNow')}
	</h2>
	<Card class="p-1" data-testid="running-now">
		{#if !runs.data?.length}
			<p class="p-3 text-sm text-muted-foreground">{t('overview.nothingRunning')}</p>
		{:else}
			<ul class="flex flex-col">
				{#each runs.data as run (run.id)}
					{@const agent = byId.get(run.agentId)}
					<li
						class="flex items-center gap-3 rounded-md px-3 py-2 hover:bg-muted/50"
						data-testid="running-run"
						data-status={run.status}
					>
						{#if agent}<AgentAvatar appearance={agent.appearance} size="sm" />{/if}
						<div class="flex min-w-0 flex-1 flex-col">
							<a
								href="/agents/{run.agentId}/threads/{run.threadId}"
								class="truncate text-sm font-medium hover:underline"
							>
								{agent?.name ?? ''}
							</a>
							<span class="text-xs text-muted-foreground">
								{t(`overview.runStatus.${run.status}`)}
								{#if run.startedAt}
									· <span class="tabular-nums">
										{formatElapsed((now - Date.parse(run.startedAt)) / 1000)}
									</span>
								{/if}
							</span>
						</div>
						<Button
							variant="ghost"
							size="icon"
							aria-label={t('overview.stopRun', { name: agent?.name ?? '' })}
							title={t('chat.composer.stop')}
							onclick={() => stop(run)}
						>
							<Square class="fill-current" />
						</Button>
					</li>
				{/each}
			</ul>
		{/if}
	</Card>
</section>
