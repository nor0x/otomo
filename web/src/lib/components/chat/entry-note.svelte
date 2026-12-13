<script lang="ts">
	import {
		AlertTriangle,
		Archive,
		Bot,
		ChevronRight,
		FileBox,
		Info,
		MessageCircleQuestion,
		RotateCcw
	} from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import {
		retryRun,
		type CompactionPayload,
		type ErrorPayload,
		type NoticePayload,
		type ThreadEntry
	} from '#lib/api/threads.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn, newRequestId } from '#lib/utils.ts';

	// Entries that are not messages or tool calls: notices, errors, compaction summaries, and cards
	// whose features come with later specs (questions/approvals 15, artifacts 14, delegation 17).

	let {
		kind,
		entry,
		answered = false
	}: {
		kind: 'notice' | 'error' | 'compaction' | 'input' | 'artifact' | 'delegation';
		entry: ThreadEntry;
		answered?: boolean;
	} = $props();

	let summaryOpen = $state(false);
	let retrying = $state(false);

	async function retry(runId: string) {
		retrying = true;
		try {
			await retryRun(runId, newRequestId());
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : t('chat.error.retryFailed'));
		} finally {
			retrying = false;
		}
	}
</script>

{#if kind === 'notice'}
	{@const notice = entry.payload as NoticePayload}
	<p
		class={cn(
			'flex items-center justify-center gap-1.5 text-center text-xs',
			notice.level === 'Warning' ? 'text-status-waiting' : 'text-muted-foreground'
		)}
		data-testid="notice"
		data-code={notice.code}
	>
		{#if notice.level === 'Warning'}<AlertTriangle class="size-3.5" />{:else}<Info
				class="size-3.5"
			/>{/if}
		{notice.text}
	</p>
{:else if kind === 'error'}
	{@const error = entry.payload as ErrorPayload}
	<div
		role="alert"
		class="flex items-start gap-3 rounded-lg border border-destructive/40 bg-destructive/5 p-3 text-sm"
		data-testid="error-entry"
		data-code={error.code}
	>
		<AlertTriangle class="mt-0.5 size-4 shrink-0 text-destructive" />
		<div class="min-w-0 flex-1">
			<p class="font-medium">{t('chat.error.title')}</p>
			<p class="break-words text-muted-foreground">{error.message}</p>
		</div>
		{#if error.retryable && entry.runId}
			{@const runId = entry.runId}
			<Button variant="outline" size="sm" disabled={retrying} onclick={() => retry(runId)}>
				<RotateCcw />{t('chat.error.retry')}
			</Button>
		{/if}
	</div>
{:else if kind === 'compaction'}
	{@const compaction = entry.payload as CompactionPayload}
	<div class="text-center text-xs text-muted-foreground" data-testid="compaction">
		<button
			type="button"
			class="inline-flex items-center gap-1.5 hover:text-foreground"
			aria-expanded={summaryOpen}
			onclick={() => (summaryOpen = !summaryOpen)}
		>
			<Archive class="size-3.5" />
			{t('chat.compaction.title')}
			<ChevronRight class={cn('size-3.5 transition-transform', summaryOpen && 'rotate-90')} />
		</button>
		{#if summaryOpen}
			<p class="mt-2 rounded-md bg-muted p-3 text-left whitespace-pre-wrap">{compaction.summary}</p>
		{/if}
	</div>
{:else}
	{@const Icon = kind === 'input' ? MessageCircleQuestion : kind === 'artifact' ? FileBox : Bot}
	{@const title =
		kind === 'artifact'
			? ((entry.payload as { title?: string }).title ?? t('chat.placeholder.artifact'))
			: kind === 'input'
				? t('chat.placeholder.input')
				: t('chat.placeholder.delegation')}
	<div
		class="flex items-center gap-3 rounded-lg border border-dashed p-3 text-sm"
		data-testid="placeholder-card"
		data-kind={kind}
	>
		<Icon class="size-4 shrink-0 text-muted-foreground" />
		<div class="min-w-0 flex-1">
			<p class="truncate font-medium">{title}</p>
			<p class="text-xs text-muted-foreground">
				{kind === 'input' && answered
					? t('chat.placeholder.answered')
					: t('chat.placeholder.later', {
							milestone: kind === 'input' ? 'M3' : kind === 'artifact' ? 'M5' : 'M7'
						})}
			</p>
		</div>
	</div>
{/if}
