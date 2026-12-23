<script lang="ts">
	import { ChevronRight, MousePointerClick, Paperclip } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { getConnection } from '#lib/api/client.ts';
	import type { ThreadEntry, UserMessagePayload } from '#lib/api/threads.ts';
	import ServerImage from '#lib/components/common/server-image.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { getBridge, type NativeBridge } from '#lib/native/index.ts';
	import { formatBytes } from './format.ts';
	import MentionChip from './mention-chip.svelte';

	let {
		entry,
		bridge = getBridge()
	}: { entry: ThreadEntry; bridge?: Pick<NativeBridge, 'share'> } = $props();

	const payload = $derived(entry.payload as UserMessagePayload);
	// A click in a UI the agent produced (spec 27 §6.4): a compact bubble with what was clicked and what it sent.
	const uiAction = $derived(payload.uiAction ?? null);
	let detailsOpen = $state(false);
	const json = (value: unknown) => JSON.stringify(value, null, 2);

	function showSource() {
		const source = uiAction?.source;
		if (source?.kind !== 'Message' || source.entrySeq == null || source.blockIndex == null) return;
		const message = document.querySelector(
			`[data-testid="assistant-message"][data-seq="${source.entrySeq}"]`
		);
		const block = message?.querySelectorAll<HTMLElement>('.md-openui')[source.blockIndex];
		if (!block) {
			toast.info(t('openui.action.sourceGone'));
			return;
		}
		block.scrollIntoView({ behavior: 'smooth', block: 'center' });
	}
	// The text with its valid mentions as chips (spec 23 §7.6).
	const segments = $derived.by(() => {
		const parts: { text: string; slug?: string }[] = [];
		let at = 0;
		for (const m of [...(payload.mentions ?? [])].sort((a, b) => a.start - b.start)) {
			if (m.start < at || m.start + m.length > payload.text.length) continue;
			if (m.start > at) parts.push({ text: payload.text.slice(at, m.start) });
			parts.push({ text: payload.text.slice(m.start, m.start + m.length), slug: m.slug });
			at = m.start + m.length;
		}
		if (at < payload.text.length) parts.push({ text: payload.text.slice(at) });
		return parts;
	});
	const fileUrl = (id: string, download = false) =>
		`${getConnection().baseUrl}/api/files/${id}${download ? '?download=true' : ''}`;
	// Native apps send a bearer token, which a link cannot carry: the bridge downloads the file and
	// offers it through the share sheet or a save dialog (D42).
	const usesToken = !!getConnection().token;

	async function shareFile(fileId: string) {
		try {
			await bridge.share({ fileId });
		} catch {
			toast.error(t('files.download.failed'));
		}
	}
</script>

{#snippet chip(name: string, size: number)}
	<Paperclip class="size-3.5" />
	<span class="max-w-48 truncate">{name}</span>
	<span class="text-muted-foreground">{formatBytes(size)}</span>
{/snippet}

<div class="flex flex-col items-end gap-2" data-testid="user-message" data-seq={entry.seq}>
	{#if payload.submittedBy !== 'User'}
		<span class="text-xs text-muted-foreground">
			{t(`chat.message.from.${payload.submittedBy}`)}
		</span>
	{/if}
	{#if payload.attachments.length}
		<ul class="flex max-w-[85%] flex-wrap justify-end gap-2">
			{#each payload.attachments as file (file.fileId)}
				<li>
					{#if file.mimeType.startsWith('image/')}
						<ServerImage
							url={fileUrl(file.fileId)}
							alt={file.fileName}
							class="max-h-48 max-w-64 rounded-lg border object-cover"
						/>
					{:else if usesToken}
						<button
							type="button"
							class="inline-flex items-center gap-1.5 rounded-md border bg-surface px-2 py-1 text-xs hover:bg-muted"
							data-testid="attachment-chip"
							onclick={() => void shareFile(file.fileId)}
						>
							{@render chip(file.fileName, file.sizeBytes)}
						</button>
					{:else}
						<a
							href={fileUrl(file.fileId, true)}
							class="inline-flex items-center gap-1.5 rounded-md border bg-surface px-2 py-1 text-xs hover:bg-muted"
							data-testid="attachment-chip"
						>
							{@render chip(file.fileName, file.sizeBytes)}
						</a>
					{/if}
				</li>
			{/each}
		</ul>
	{/if}
	{#if uiAction}
		<div
			class="flex max-w-[85%] flex-col gap-1 rounded-2xl rounded-br-md border bg-surface px-3 py-2 text-sm"
			data-testid="ui-action-message"
		>
			<div class="flex items-center gap-1.5">
				<MousePointerClick class="size-3.5 shrink-0 text-muted-foreground" />
				<span class="min-w-0" data-testid="ui-action-title">
					{uiAction.formName ? t('openui.action.submitted') : t('openui.action.clicked')}
					<strong data-testid="ui-action-label">{uiAction.formName || uiAction.label}</strong>
				</span>
				{#if uiAction.source.kind === 'Message'}
					<button
						type="button"
						class="ml-auto shrink-0 text-xs text-muted-foreground hover:text-foreground hover:underline"
						onclick={showSource}
						data-testid="ui-action-source"
					>
						{t('openui.action.source')}
					</button>
				{/if}
			</div>
			<p class="whitespace-pre-wrap text-muted-foreground" data-testid="ui-action-text">
				{payload.text}
			</p>
			{#if uiAction.formState || uiAction.context != null}
				<button
					type="button"
					class="inline-flex items-center gap-1 self-start text-xs text-muted-foreground hover:text-foreground"
					aria-expanded={detailsOpen}
					onclick={() => (detailsOpen = !detailsOpen)}
					data-testid="ui-action-details-toggle"
				>
					<ChevronRight class={['size-3 transition-transform', detailsOpen && 'rotate-90']} />
					{t('openui.action.details')}
				</button>
				{#if detailsOpen}
					<div class="flex flex-col gap-1 text-xs" data-testid="ui-action-details">
						{#if uiAction.formState}
							<span class="font-medium">{t('openui.action.form')}</span>
							<pre class="max-h-48 overflow-auto rounded bg-muted p-2">{json(
									uiAction.formState
								)}</pre>
						{/if}
						{#if uiAction.context != null}
							<span class="font-medium">{t('openui.action.context')}</span>
							<pre class="max-h-48 overflow-auto rounded bg-muted p-2">{json(
									uiAction.context
								)}</pre>
						{/if}
					</div>
				{/if}
			{/if}
		</div>
	{:else if payload.text}
		<div
			class="max-w-[85%] rounded-2xl rounded-br-md bg-primary px-4 py-2 whitespace-pre-wrap text-primary-foreground"
		>
			{#each segments as part, i (i)}{#if part.slug}<MentionChip
						slug={part.slug}
						class="bg-transparent text-primary-foreground ring-1 ring-primary-foreground/50 hover:bg-transparent hover:underline"
					/>{:else}{part.text}{/if}{/each}
		</div>
	{/if}
</div>
