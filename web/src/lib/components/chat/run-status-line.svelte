<script lang="ts">
	import { formatNumber } from '#lib/i18n/format.ts';
	import { LoaderCircle } from '@lucide/svelte';
	import type { Run, ThreadEntry } from '#lib/api/threads.ts';
	import { t } from '#lib/i18n/t.ts';
	import { summarizeArguments, type ChatItem } from './chat-items.ts';
	import { formatCost, formatElapsed } from './format.ts';

	// "Thinking…", "Running web_fetch: https://…", "Waiting for your approval", elapsed time (spec 19 §6.3).

	let { run, items, entries }: { run: Run; items: ChatItem[]; entries: ThreadEntry[] } = $props();

	let now = $state(Date.now());
	$effect(() => {
		const timer = setInterval(() => (now = Date.now()), 1000);
		return () => clearInterval(timer);
	});

	const calls = $derived(
		items.flatMap((i) => (i.kind === 'tool' ? [i.call] : i.kind === 'tool-group' ? i.calls : []))
	);
	const label = $derived.by(() => {
		if (run.status === 'Queued') return t('chat.status.queued');
		if (run.status === 'WaitingForInput') return t('chat.status.waitingForInput');
		const awaiting = calls.find((c) => c.runId === run.id && c.status === 'AwaitingApproval');
		if (awaiting) return t('chat.status.waitingForApproval');
		const running = calls.find((c) => c.runId === run.id && c.status === 'Running');
		if (running) {
			const summary = running.progress ?? summarizeArguments(running.name, running.argumentsJson);
			return summary
				? t('chat.status.runningTool', { tool: running.name, summary })
				: t('chat.status.runningToolOnly', { tool: running.name });
		}
		const streaming = entries.findLast((e) => e.state === 'Streaming');
		if (streaming && (streaming.payload as { text?: string }).text) return t('chat.status.writing');
		return t('chat.status.thinking');
	});
	const elapsed = $derived(
		run.startedAt ? formatElapsed((now - Date.parse(run.startedAt)) / 1000) : null
	);
	const usage = $derived(
		t('chat.status.usage', {
			input: formatNumber(run.inputTokens),
			output: formatNumber(run.outputTokens),
			cost: formatCost(run.costMicroUsd)
		})
	);
</script>

<div
	class="flex items-center gap-2 px-1 text-xs text-muted-foreground"
	role="status"
	title={usage}
	data-testid="run-status"
	data-status={run.status}
>
	<LoaderCircle class="size-3.5 animate-spin motion-reduce:animate-none" />
	<span class="min-w-0 truncate">{label}</span>
	{#if elapsed}<span class="tabular-nums">· {elapsed}</span>{/if}
</div>
