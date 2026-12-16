<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { formatDateTime, formatDuration, formatTime } from '#lib/i18n/format.ts';
	import {
		Bot,
		ChevronRight,
		CircleAlert,
		Footprints,
		Hand,
		RotateCcw,
		ScrollText,
		Wrench
	} from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import {
		argumentsText,
		barKinds,
		getRunTrace,
		isRunOpen,
		layoutBars,
		traceQueryKeys,
		tracePollMs,
		type TraceItem,
		type TraceItemKind
	} from '#lib/api/trace.ts';
	import { formatTokens, formatUsd } from '#lib/api/usage.ts';
	import { microUsd } from '#lib/components/usage/format.ts';
	import { seriesColor } from '#lib/components/charts/chart.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The run trace (spec 18 §7): totals, then a waterfall of steps, model calls, tool calls and waits on the run's
	// time axis; each row expands to its details. Polled while the run is open. Arguments, result previews and error
	// messages are untrusted text (D16) and only ever rendered as text.

	let { runId, compact = false }: { runId: string; compact?: boolean } = $props();

	const trace = createQuery(() => ({
		queryKey: traceQueryKeys.trace(runId),
		queryFn: () => getRunTrace(runId),
		refetchInterval: (query: { state: { data?: { run: { status: string } } } }) =>
			query.state.data && isRunOpen(query.state.data.run.status as never) ? tracePollMs : false
	}));

	const layout = $derived(
		trace.data ? layoutBars(trace.data, new Date(trace.dataUpdatedAt || Date.now())) : null
	);
	let expanded = $state<Record<string, boolean>>({});

	const kindIcon = {
		Step: Footprints,
		ModelCall: Bot,
		ToolCall: Wrench,
		InputRequest: Hand,
		Restart: RotateCcw,
		Error: CircleAlert
	} satisfies Record<TraceItemKind, unknown>;

	function barColor(kind: TraceItemKind): string {
		return seriesColor(barKinds.indexOf(kind));
	}

	function label(item: TraceItem): string {
		switch (item.kind) {
			case 'Step':
				return t('trace.step', { n: (item.stepIndex ?? 0) + 1 });
			case 'InputRequest':
				return t(`trace.input.${item.input?.kind ?? 'Question'}` as MessageKey);
			case 'Restart':
				return t('trace.restart', { count: item.restart?.count ?? 1 });
			case 'Error':
				return item.error?.code ?? t('trace.kind.Error');
			default:
				return item.label;
		}
	}

	function tooltip(item: TraceItem): string {
		return `${label(item)} · ${formatDuration(item.durationMs)}`;
	}
</script>

{#if trace.isError}
	<p role="alert" class="text-sm text-destructive">{trace.error?.message}</p>
{:else if !trace.data || !layout}
	<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
{:else}
	{@const data = trace.data}
	{@const totals = data.totals}
	<div class="flex flex-col gap-4" data-testid="run-trace" data-status={data.run.status}>
		{#if !compact}
			<div class="flex flex-wrap items-center gap-x-4 gap-y-1 text-sm">
				<span class="font-medium">{data.agentName}</span>
				<span class="rounded-full border px-2 py-0.5 text-xs" data-testid="trace-status">
					{t(`trace.status.${data.run.status}` as MessageKey)}
				</span>
				<span class="text-muted-foreground">
					{formatDateTime(data.run.startedAt ?? data.run.createdAt)}
				</span>
				{#if data.run.threadId}
					<a
						class="underline"
						href="/agents/{data.run.agentId}/threads/{data.run.threadId}"
						data-testid="trace-thread-link"
					>
						{data.threadTitle || t('trace.openThread')}
					</a>
				{/if}
				<a
					class="flex items-center gap-1 underline"
					href="/logs?runId={data.run.id}"
					data-testid="trace-logs-link"
				>
					<ScrollText class="size-3.5" />{t('trace.logs')}
				</a>
				{#if data.traceId}
					<span class="font-mono text-xs text-muted-foreground" title={t('trace.traceId')}>
						{data.traceId}
					</span>
				{/if}
			</div>
		{/if}

		<dl
			class={cn(
				'grid gap-2',
				compact ? 'grid-cols-2' : 'grid-cols-2 sm:grid-cols-3 lg:grid-cols-6'
			)}
			data-testid="trace-totals"
		>
			<div class="rounded-md border p-3">
				<dt class="text-xs text-muted-foreground">{t('trace.totals.duration')}</dt>
				<dd class="text-lg font-semibold tabular-nums" data-testid="trace-duration">
					{formatDuration(totals.durationMs)}
				</dd>
			</div>
			<div class="rounded-md border p-3">
				<dt class="text-xs text-muted-foreground">{t('trace.totals.active')}</dt>
				<dd class="text-lg font-semibold tabular-nums">{formatDuration(totals.activeMs)}</dd>
			</div>
			<div class="rounded-md border p-3">
				<dt class="text-xs text-muted-foreground">{t('trace.totals.waiting')}</dt>
				<dd class="text-lg font-semibold tabular-nums">{formatDuration(totals.waitingMs)}</dd>
				{#if totals.approvalWaitMs > 0}
					<dd class="text-xs text-muted-foreground">
						{t('trace.totals.approvals', { time: formatDuration(totals.approvalWaitMs) })}
					</dd>
				{/if}
			</div>
			<div class="rounded-md border p-3">
				<dt class="text-xs text-muted-foreground">{t('trace.totals.tokens')}</dt>
				<dd class="text-lg font-semibold tabular-nums">
					{formatTokens(totals.inputTokens + totals.outputTokens)}
				</dd>
				<dd class="text-xs text-muted-foreground">
					{t('usage.tokensInOut', {
						input: formatTokens(totals.inputTokens),
						output: formatTokens(totals.outputTokens)
					})}
				</dd>
			</div>
			<div class="rounded-md border p-3">
				<dt class="text-xs text-muted-foreground">{t('usage.cost')}</dt>
				<dd class="text-lg font-semibold tabular-nums" data-testid="trace-cost">
					{formatUsd(microUsd(totals.costMicroUsd))}
				</dd>
			</div>
			<div class="rounded-md border p-3">
				<dt class="text-xs text-muted-foreground">{t('trace.totals.calls')}</dt>
				<dd class="text-sm tabular-nums">
					{t('trace.totals.counts', {
						steps: totals.steps,
						models: totals.modelCalls,
						tools: totals.toolCalls
					})}
				</dd>
				{#if totals.restarts > 0}
					<dd class="text-xs text-muted-foreground">
						{t('trace.restart', { count: totals.restarts })}
					</dd>
				{/if}
			</div>
		</dl>

		<div class="flex flex-wrap items-center gap-x-4 gap-y-1 text-xs" data-testid="trace-legend">
			{#each barKinds as kind (kind)}
				<span class="flex items-center gap-1.5">
					<span class="h-2.5 w-4 rounded-sm" style:background={barColor(kind)}></span>
					{t(`trace.kind.${kind}` as MessageKey)}
				</span>
			{/each}
			<span class="text-muted-foreground">
				{t('trace.span', { time: formatDuration(layout.spanMs) })}
			</span>
		</div>

		<ol
			class="flex flex-col rounded-md border"
			aria-label={t('trace.waterfall')}
			data-testid="trace-rows"
		>
			{#each data.items as item, i (item.id)}
				{@const bar = layout.bars[i]}
				{@const open = !!expanded[item.id]}
				{@const Icon = kindIcon[item.kind]}
				<li class="border-b last:border-b-0" data-testid="trace-row" data-kind={item.kind}>
					<button
						type="button"
						class={cn(
							'flex w-full gap-2 px-3 py-1.5 text-left text-sm hover:bg-accent/50',
							compact ? 'flex-col' : 'flex-col sm:flex-row sm:items-center'
						)}
						aria-expanded={open}
						onclick={() => (expanded[item.id] = !open)}
					>
						<span
							class={cn('flex min-w-0 items-center gap-1.5', !compact && 'sm:w-2/5 sm:shrink-0')}
							style:padding-left="{item.depth * 1}rem"
						>
							<ChevronRight
								class={cn(
									'size-3.5 shrink-0 text-muted-foreground transition-transform',
									open && 'rotate-90'
								)}
							/>
							<Icon
								class={cn(
									'size-3.5 shrink-0',
									item.kind === 'Error'
										? 'text-status-error'
										: item.kind === 'Restart'
											? 'text-status-waiting'
											: 'text-muted-foreground'
								)}
							/>
							<span class="truncate" title={item.label}>{label(item)}</span>
							{#if item.kind === 'Step'}
								<span class="truncate font-mono text-xs text-muted-foreground">{item.label}</span>
							{/if}
							{#if item.modelCall?.fallbackFromModelId}
								<span
									class="shrink-0 rounded-full border px-1.5 text-[10px] text-muted-foreground"
									data-testid="trace-fallback"
								>
									{t('trace.fallback')}
								</span>
							{/if}
							{#if item.status && item.kind === 'ToolCall'}
								<span class="shrink-0 text-xs text-muted-foreground">
									{t(`trace.toolStatus.${item.status}` as MessageKey)}
								</span>
							{/if}
							<span class="ml-auto shrink-0 pl-2 text-xs text-muted-foreground tabular-nums">
								{item.startedAt ? formatDuration(item.durationMs) : ''}
							</span>
						</span>
						<!-- Full width under the label when stacked (flex-1 would make it 0 high in a column). -->
						<span
							class={cn('relative h-4 w-full min-w-0 shrink-0', !compact && 'sm:w-auto sm:flex-1')}
							aria-hidden="true"
						>
							<span class="absolute inset-x-0 top-1/2 h-px bg-[var(--chart-grid)]"></span>
							{#if bar && (item.kind === 'Restart' || item.kind === 'Error')}
								<span
									class={cn(
										'absolute top-0 h-4 w-1 rounded-full',
										item.kind === 'Error' ? 'bg-status-error' : 'bg-status-waiting'
									)}
									style:left="{bar.left}%"
									title={tooltip(item)}
								></span>
							{:else if bar}
								<span
									class={cn('absolute top-0.5 h-3 rounded-sm', bar.open && 'animate-pulse')}
									style:left="{bar.left}%"
									style:width="{bar.width}%"
									style:background={barColor(item.kind)}
									title={tooltip(item)}
									data-testid="trace-bar"
								></span>
							{/if}
						</span>
					</button>
					{#if open}
						<dl
							class="grid gap-x-4 gap-y-1 bg-muted/30 px-3 py-3 pl-9 text-xs sm:grid-cols-[9rem_1fr]"
							data-testid="trace-details"
						>
							{#if item.startedAt}
								<dt class="text-muted-foreground">{t('trace.detail.started')}</dt>
								<dd class="tabular-nums">{formatTime(item.startedAt)}</dd>
								<dt class="text-muted-foreground">{t('trace.detail.duration')}</dt>
								<dd class="tabular-nums">
									{item.endedAt ? formatDuration(item.durationMs) : t('trace.detail.open')}
								</dd>
							{/if}
							{#if item.modelCall}
								{@const m = item.modelCall}
								<dt class="text-muted-foreground">{t('trace.detail.model')}</dt>
								<dd class="font-mono">{m.modelId}</dd>
								{#if m.fallbackFromModelId}
									<dt class="text-muted-foreground">{t('trace.detail.fallbackFrom')}</dt>
									<dd class="font-mono">{m.fallbackFromModelId}</dd>
								{/if}
								<dt class="text-muted-foreground">{t('trace.detail.purpose')}</dt>
								<dd>{m.purpose}</dd>
								<dt class="text-muted-foreground">{t('trace.totals.tokens')}</dt>
								<dd class="tabular-nums">
									{t('trace.detail.tokens', {
										input: formatTokens(m.inputTokens),
										output: formatTokens(m.outputTokens),
										cached: formatTokens(m.cachedInputTokens)
									})}
								</dd>
								<dt class="text-muted-foreground">{t('usage.cost')}</dt>
								<dd class="tabular-nums">{formatUsd(microUsd(m.costMicroUsd))}</dd>
								{#if m.latencyMs !== null}
									<dt class="text-muted-foreground">{t('trace.detail.latency')}</dt>
									<dd class="tabular-nums">{formatDuration(m.latencyMs)}</dd>
								{/if}
								{#if m.finishReason}
									<dt class="text-muted-foreground">{t('trace.detail.finishReason')}</dt>
									<dd class="font-mono">{m.finishReason}</dd>
								{/if}
							{/if}
							{#if item.toolCall}
								{@const c = item.toolCall}
								{@const args = argumentsText(item)}
								<dt class="text-muted-foreground">{t('trace.detail.tool')}</dt>
								<dd class="font-mono">{c.toolName} · {c.source}</dd>
								<dt class="text-muted-foreground">{t('trace.detail.status')}</dt>
								<dd>{t(`trace.toolStatus.${c.status}` as MessageKey)}</dd>
								{#if c.approvalWaitMs !== null}
									<dt class="text-muted-foreground">{t('trace.detail.approvalWait')}</dt>
									<dd class="tabular-nums" data-testid="trace-approval-wait">
										{formatDuration(c.approvalWaitMs)}
									</dd>
								{/if}
								{#if c.executionMs !== null}
									<dt class="text-muted-foreground">{t('trace.detail.execution')}</dt>
									<dd class="tabular-nums">{formatDuration(c.executionMs)}</dd>
								{/if}
								{#if c.restartCount > 0}
									<dt class="text-muted-foreground">{t('trace.detail.restarts')}</dt>
									<dd>{c.restartCount}</dd>
								{/if}
								{#if args}
									<dt class="text-muted-foreground">{t('trace.detail.arguments')}</dt>
									<dd>
										<pre
											{@attach scrollable}
											class="max-h-64 overflow-auto font-mono whitespace-pre-wrap"
											data-testid="trace-arguments">{args}</pre>
									</dd>
								{/if}
								{#if c.resultPreview}
									<dt class="text-muted-foreground">{t('trace.detail.result')}</dt>
									<dd>
										<pre
											{@attach scrollable}
											class="max-h-64 overflow-auto font-mono whitespace-pre-wrap"
											data-testid="trace-result">{c.resultPreview}</pre>
									</dd>
								{/if}
							{/if}
							{#if item.input}
								<dt class="text-muted-foreground">{t('trace.detail.status')}</dt>
								<dd>{item.input.status}</dd>
								{#if item.input.waitMs !== null}
									<dt class="text-muted-foreground">{t('trace.detail.wait')}</dt>
									<dd class="tabular-nums">{formatDuration(item.input.waitMs)}</dd>
								{/if}
								{#if item.input.decision}
									<dt class="text-muted-foreground">{t('trace.detail.decision')}</dt>
									<dd>{item.input.decision}</dd>
								{/if}
							{/if}
							{#if item.restart}
								<dt class="text-muted-foreground">{t('trace.detail.task')}</dt>
								<dd class="font-mono">{item.restart.taskKind}</dd>
								<dt class="text-muted-foreground">{t('trace.detail.restarts')}</dt>
								<dd>{item.restart.count}</dd>
							{/if}
							{#if item.error}
								<dt class="text-muted-foreground">{t('trace.detail.error')}</dt>
								<dd class="font-mono">{item.error.code}</dd>
								{#if item.error.message}
									<dt class="text-muted-foreground">{t('trace.detail.message')}</dt>
									<dd class="break-words whitespace-pre-wrap">{item.error.message}</dd>
								{/if}
							{/if}
						</dl>
					{/if}
				</li>
			{/each}
		</ol>
	</div>
{/if}
