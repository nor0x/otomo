<script lang="ts">
	import { Square } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { ApiError } from '#lib/api/errors.ts';
	import { cancelRun, type Run } from '#lib/api/threads.ts';
	import AgentAvatar from '#lib/avatars/agent-avatar.svelte';
	import { formatElapsed } from '#lib/components/chat/format.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { t } from '#lib/i18n/t.ts';
	import type { LiveAgent } from './live-agents.svelte.ts';

	// "Running now" on the overview (D18; the `runningNow` widget of spec 20): the workspace status's running
	// runs, which the page refetches when a run changes state.

	let { agents, runs, title }: { agents: LiveAgent[]; runs: Run[]; title?: string } = $props();
	const headingId = $props.id();

	const byId = $derived(new Map(agents.map((a) => [a.id, a])));
	const sorted = $derived([...runs].sort((a, b) => a.createdAt.localeCompare(b.createdAt)));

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

<section aria-labelledby={headingId} class="flex flex-col gap-3">
	<h2 id={headingId} class="flex min-h-8 items-center text-sm font-semibold">
		{title || t('overview.runningNow')}
	</h2>
	<Card class="p-1" data-testid="running-now">
		{#if !sorted.length}
			<p class="p-3 text-sm text-muted-foreground">{t('overview.nothingRunning')}</p>
		{:else}
			<ul class="flex flex-col">
				{#each sorted as run (run.id)}
					{@const agent = byId.get(run.agentId)}
					<li
						class="flex items-center gap-3 rounded-md px-3 py-2 hover:bg-muted/50"
						data-testid="running-run"
						data-status={run.status}
						data-agent={run.agentId}
					>
						{#if agent}<AgentAvatar
								seed={agent.appearance.avatarSeed}
								agentId={agent.id}
								size={28}
							/>{/if}
						<div class="flex min-w-0 flex-1 flex-col">
							<a
								href="/agents/{run.agentId}/threads/{run.threadId}"
								class="truncate text-sm font-medium hover:underline"
							>
								{agent?.name ?? ''}
							</a>
							<span class="text-xs text-muted-foreground">
								{t(`overview.runStatus.${run.status}`)}
								{#if run.origin === 'Delegation'}· {t('overview.delegated')}{/if}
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
