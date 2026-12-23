<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import {
		AlertTriangle,
		Archive,
		ChevronRight,
		Info,
		RotateCcw,
		Settings,
		Terminal
	} from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import {
		retryRun,
		type CompactionPayload,
		type DelegationPayload,
		type ErrorPayload,
		type ExternalEventPayload,
		type NoticePayload,
		type ThreadEntry
	} from '#lib/api/threads.ts';
	import { page } from '$app/state';
	import { ApiError } from '#lib/api/errors.ts';
	import type { ArtifactPublishedPayload } from '#lib/api/artifacts.ts';
	import ArtifactCard from '#lib/components/artifacts/artifact-card.svelte';
	import DelegationCard from './delegation-card.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { externalSummary } from './chat-items.ts';
	import { formatDateTime } from '#lib/i18n/format.ts';
	import { cn, newRequestId } from '#lib/utils.ts';

	// Entries that are not messages, tool calls or input requests: notices, errors, compaction summaries, artifact
	// cards (spec 14), delegation cards (spec 17) and events of external CLIs that otomo does not map (spec 08, shown
	// as text only: CLI output is untrusted).

	let {
		kind,
		entry
	}: {
		kind: 'notice' | 'error' | 'compaction' | 'artifact' | 'delegation' | 'external';
		entry: ThreadEntry;
	} = $props();

	let summaryOpen = $state(false);

	// What an external CLI agent's error asks the user to do, in the agent's Harness settings.
	function actionLabel(action: string | null | undefined): string | null {
		switch (action) {
			case 'install':
				return t('chat.error.action.install');
			case 'signIn':
				return t('chat.error.action.signIn');
			case 'acknowledgeTerms':
				return t('chat.error.action.acknowledgeTerms');
			case 'chooseAccount':
				return t('chat.error.action.chooseAccount');
			case 'signInAccount':
				return t('chat.error.action.signInAccount');
			case 'limits':
				return t('chat.error.action.limits');
			default:
				return null;
		}
	}

	/** Account actions lead to the account cards; the others to the agent's Harness settings. */
	function actionHref(action: string | null | undefined, agentId: string): string {
		return action === 'signInAccount' || action === 'limits'
			? '/settings/providers'
			: `/agents/${agentId}/settings/harness`;
	}

	function eventTitle(payload: ExternalEventPayload): string {
		const { label, detail } = externalSummary(payload);
		return detail
			? t('chat.externalEventDetail', { type: label, detail })
			: t('chat.externalEvent', { type: label });
	}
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
			'flex items-center justify-center gap-1.5 text-center text-xs wrap-anywhere',
			notice.level === 'Warning' ? 'text-status-waiting' : 'text-muted-foreground'
		)}
		data-testid="notice"
		data-code={notice.code}
	>
		{#if notice.level === 'Warning'}<AlertTriangle class="size-3.5 shrink-0" />{:else}<Info
				class="size-3.5 shrink-0"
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
			{#if error.resetsAt}
				<p class="text-xs text-muted-foreground" data-testid="error-resets">
					{t('chat.error.resetsAt', { when: formatDateTime(error.resetsAt) })}
				</p>
			{/if}
		</div>
		{#if actionLabel(error.action) && (page.params.id || error.action === 'limits' || error.action === 'signInAccount')}
			<Button
				variant="outline"
				size="sm"
				href={actionHref(error.action, page.params.id ?? '')}
				data-testid="error-action"
			>
				<Settings />{actionLabel(error.action)}
			</Button>
		{/if}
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
{:else if kind === 'artifact'}
	<ArtifactCard payload={entry.payload as ArtifactPublishedPayload} />
{:else if kind === 'external'}
	{@const external = entry.payload as ExternalEventPayload}
	<details class="text-xs text-muted-foreground" data-testid="external-event">
		<summary class="flex cursor-pointer items-center gap-1.5 wrap-anywhere">
			<Terminal class="size-3.5 shrink-0" />{eventTitle(external)}
		</summary>
		<pre
			{@attach scrollable}
			class="mt-2 max-h-64 overflow-auto rounded-md bg-muted p-3 break-all whitespace-pre-wrap">{JSON.stringify(
				external.event,
				null,
				2
			)}</pre>
	</details>
{:else}
	<DelegationCard payload={entry.payload as DelegationPayload} />
{/if}
