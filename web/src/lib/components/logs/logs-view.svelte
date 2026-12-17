<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { formatDateTime } from '#lib/i18n/format.ts';
	import { untrack } from 'svelte';
	import { ChevronRight, Pause, Play, ScrollText, X } from '@lucide/svelte';
	import { createInfiniteQuery, createQuery } from '@tanstack/svelte-query';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import VirtualList from '#lib/components/common/virtual-list.svelte';
	import {
		listLogs,
		logLevels,
		logQueryKeys,
		logRanges,
		logTime,
		maxRows,
		mergeNewer,
		propertiesText,
		tailIntervalMs,
		type LogEvent,
		type LogFilter,
		type LogLevel,
		type LogPage,
		type LogRange
	} from '#lib/api/logs.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The logs table (spec 18 §7): level filter, search, time range, live tail (polls every 2 s while on), rows that
	// expand to the full message, exception, IDs and properties. Everything in a log event is untrusted text (D16):
	// it is only ever interpolated as text.

	let {
		agentId,
		runId = $bindable(),
		sandboxId = $bindable(),
		agentNames
	}: {
		/** Fixed agent (the agent's Logs page). */
		agentId?: string;
		/** Filters from the URL (e.g. "logs of this run"); the user can clear them. */
		runId?: string;
		sandboxId?: string;
		/** Agent names for the agent column; without it the column is left out. */
		agentNames?: Map<string, string>;
	} = $props();

	const select = 'h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs';

	let level = $state<LogLevel | ''>('Information');
	let range = $state<LogRange>('24h');
	let search = $state('');
	let q = $state('');
	let tail = $state(false);
	let expanded = $state<Record<number, boolean>>({});

	// Search waits for a pause in typing.
	$effect(() => {
		const value = search;
		const timer = setTimeout(() => (q = value), 300);
		return () => clearTimeout(timer);
	});

	const filter = $derived<LogFilter>({
		agentId,
		runId,
		sandboxId,
		level: level || undefined,
		q: q.trim() || undefined,
		range
	});

	const pages = createInfiniteQuery(() => ({
		queryKey: logQueryKeys.list(filter),
		queryFn: ({ pageParam }: { pageParam: string | undefined }) => listLogs(filter, pageParam),
		initialPageParam: undefined as string | undefined,
		getNextPageParam: (page: LogPage) => page.nextCursor ?? undefined,
		refetchOnWindowFocus: false,
		staleTime: Infinity
	}));

	// The live tail polls the newest page and puts what is new on top.
	const newest = createQuery(() => ({
		queryKey: [...logQueryKeys.list(filter), 'tail'],
		queryFn: () => listLogs(filter),
		enabled: tail,
		refetchInterval: tail ? tailIntervalMs : false,
		refetchIntervalInBackground: false
	}));

	let newer = $state<LogEvent[]>([]);
	$effect(() => {
		void filter;
		untrack(() => {
			newer = [];
			expanded = {};
		});
	});
	const paged = $derived(pages.data?.pages.flatMap((p) => p.items) ?? []);
	// Rows from tail polls newer than the first page; the first page itself stays as loaded.
	$effect(() => {
		const items = newest.data?.items;
		if (!items) return;
		untrack(() => {
			newer = mergeNewer(newer.length ? newer : paged.slice(0, 1), items).filter(
				(e) => e.id > (paged[0]?.id ?? -1)
			);
		});
	});
	// Deduplicated against the first page, which may have been refetched meanwhile.
	const rows = $derived(
		[...newer.filter((e) => e.id > (paged[0]?.id ?? -1)), ...paged].slice(0, maxRows)
	);

	function loadOlder() {
		if (pages.hasNextPage && !pages.isFetchingNextPage && rows.length < maxRows)
			void pages.fetchNextPage();
	}

	function toggle(id: number) {
		expanded[id] = !expanded[id];
	}

	const levelDot: Record<LogLevel, string> = {
		Trace: 'bg-status-offline',
		Debug: 'bg-status-idle',
		Information: 'bg-status-running',
		Warning: 'bg-status-waiting',
		Error: 'bg-status-error',
		Critical: 'bg-status-error'
	};
</script>

<div class="flex min-h-0 flex-1 flex-col gap-3" data-testid="logs-view">
	<div class="flex flex-wrap items-center gap-2" role="search">
		<Input
			type="search"
			class="w-full sm:w-64"
			placeholder={t('logs.search')}
			aria-label={t('logs.search')}
			bind:value={search}
			data-testid="logs-search"
		/>
		<select class={select} bind:value={level} aria-label={t('logs.level')} data-testid="logs-level">
			<option value="">{t('logs.allLevels')}</option>
			{#each logLevels as l (l)}
				<option value={l}>
					{t('logs.atLeast', { level: t(`logs.levels.${l}` as MessageKey) })}
				</option>
			{/each}
		</select>
		<select class={select} bind:value={range} aria-label={t('logs.range')} data-testid="logs-range">
			{#each logRanges as r (r)}
				<option value={r}>{t(`logs.ranges.${r}` as MessageKey)}</option>
			{/each}
		</select>
		<Button
			variant={tail ? 'default' : 'outline'}
			size="sm"
			aria-pressed={tail}
			onclick={() => (tail = !tail)}
			data-testid="logs-tail"
		>
			{#if tail}<Pause />{:else}<Play />{/if}
			{t('logs.liveTail')}
		</Button>
		{#if runId}
			<span
				class="flex items-center gap-1 rounded-full border px-2 py-0.5 text-xs"
				data-testid="logs-run-filter"
			>
				{t('logs.runFilter', { id: runId.slice(0, 8) })}
				<button
					type="button"
					class="rounded-full p-0.5 hover:bg-accent"
					aria-label={t('logs.clearFilter')}
					onclick={() => (runId = undefined)}
				>
					<X class="size-3" />
				</button>
			</span>
		{/if}
		{#if sandboxId}
			<span class="flex items-center gap-1 rounded-full border px-2 py-0.5 text-xs">
				{t('logs.sandboxFilter', { id: sandboxId.slice(0, 8) })}
				<button
					type="button"
					class="rounded-full p-0.5 hover:bg-accent"
					aria-label={t('logs.clearFilter')}
					onclick={() => (sandboxId = undefined)}
				>
					<X class="size-3" />
				</button>
			</span>
		{/if}
		{#if tail}
			<span class="text-xs text-muted-foreground" aria-live="polite">{t('logs.tailing')}</span>
		{/if}
	</div>

	{#if pages.isError}
		<p role="alert" class="text-sm text-destructive">{pages.error?.message}</p>
	{:else if pages.isSuccess && rows.length === 0}
		<EmptyState icon={ScrollText} title={t('logs.empty')} />
	{:else if pages.isPending}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{:else}
		<div class="flex min-h-0 flex-1 flex-col overflow-hidden rounded-md border">
			<div
				class="hidden shrink-0 gap-3 border-b bg-muted/50 px-3 py-2 text-xs font-medium text-muted-foreground sm:flex"
				aria-hidden="true"
			>
				<span class="w-4"></span>
				<span class="w-24">{t('logs.time')}</span>
				<span class="w-24">{t('logs.level')}</span>
				<span class="w-48">{t('logs.category')}</span>
				{#if agentNames}<span class="w-28">{t('logs.agent')}</span>{/if}
				<span class="flex-1">{t('logs.message')}</span>
			</div>
			<VirtualList
				items={rows}
				key={(e: LogEvent) => e.id}
				estimate={37}
				onend={loadOlder}
				class="flex-1"
				role="list"
				aria-label={t('logs.title')}
				data-testid="logs-list"
			>
				{#snippet row(event: LogEvent)}
					{@const open = !!expanded[event.id]}
					{@const properties = open ? propertiesText(event) : null}
					<div
						role="listitem"
						class="border-b text-sm"
						data-testid="log-row"
						data-level={event.level}
					>
						<button
							type="button"
							class="flex w-full flex-wrap items-start gap-x-3 gap-y-0.5 px-3 py-2 text-left hover:bg-accent/50 sm:flex-nowrap"
							aria-expanded={open}
							onclick={() => toggle(event.id)}
						>
							<ChevronRight
								class={cn(
									'mt-0.5 size-4 shrink-0 text-muted-foreground transition-transform',
									open && 'rotate-90'
								)}
							/>
							<span
								class="w-24 shrink-0 font-mono text-xs leading-5 text-muted-foreground tabular-nums"
							>
								{logTime(event.timestamp)}
							</span>
							<span class="flex w-24 shrink-0 items-center gap-1.5 text-xs leading-5">
								<span class={cn('size-2 shrink-0 rounded-full', levelDot[event.level])}></span>
								{t(`logs.levels.${event.level}` as MessageKey)}
							</span>
							<span
								class="hidden w-48 shrink-0 truncate font-mono text-xs leading-5 text-muted-foreground sm:block"
								title={event.category}
							>
								{event.category}
							</span>
							{#if agentNames}
								<span class="hidden w-28 shrink-0 truncate text-xs leading-5 sm:block">
									{event.agentId
										? (agentNames.get(event.agentId) ?? event.agentId.slice(0, 8))
										: '–'}
								</span>
							{/if}
							<span
								class={cn(
									// Below time and level on phones, beside them from `sm` on.
									'min-w-0 basis-full pl-7 leading-5 sm:flex-1 sm:basis-auto sm:pl-0',
									open ? 'break-words whitespace-pre-wrap' : 'truncate'
								)}
							>
								{event.message}
							</span>
						</button>
						{#if open}
							<dl
								class="grid gap-x-4 gap-y-1 bg-muted/30 px-3 py-3 pl-10 text-xs sm:grid-cols-[8rem_1fr]"
								data-testid="log-details"
							>
								<dt class="text-muted-foreground">{t('logs.timestamp')}</dt>
								<dd class="font-mono">{formatDateTime(event.timestamp)}</dd>
								<dt class="text-muted-foreground">{t('logs.category')}</dt>
								<dd class="font-mono break-all">{event.category}</dd>
								{#if event.agentId}
									<dt class="text-muted-foreground">{t('logs.agent')}</dt>
									<dd>
										<a class="underline" href="/agents/{event.agentId}/activity/logs">
											{agentNames?.get(event.agentId) ?? event.agentId}
										</a>
									</dd>
								{/if}
								{#if event.runId}
									<dt class="text-muted-foreground">{t('logs.run')}</dt>
									<dd>
										<a class="font-mono underline" href="/runs/{event.runId}">{event.runId}</a>
									</dd>
								{/if}
								{#if event.sandboxId}
									<dt class="text-muted-foreground">{t('logs.sandbox')}</dt>
									<dd class="font-mono">{event.sandboxId}</dd>
								{/if}
								{#if event.traceId}
									<dt class="text-muted-foreground">{t('logs.traceId')}</dt>
									<dd class="font-mono break-all">{event.traceId}</dd>
								{/if}
								{#if event.exception}
									<dt class="text-muted-foreground">{t('logs.exception')}</dt>
									<dd>
										<pre
											{@attach scrollable}
											class="max-h-64 overflow-auto font-mono whitespace-pre-wrap">{event.exception}</pre>
									</dd>
								{/if}
								{#if properties}
									<dt class="text-muted-foreground">{t('logs.properties')}</dt>
									<dd>
										<pre
											{@attach scrollable}
											class="max-h-64 overflow-auto font-mono whitespace-pre-wrap"
											data-testid="log-properties">{properties}</pre>
									</dd>
								{/if}
							</dl>
						{/if}
					</div>
				{/snippet}
			</VirtualList>
			{#if pages.isFetchingNextPage}
				<p class="border-t px-3 py-2 text-xs text-muted-foreground">{t('common.loading')}</p>
			{/if}
		</div>
	{/if}
</div>
