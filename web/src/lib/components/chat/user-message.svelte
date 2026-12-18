<script lang="ts">
	import { Paperclip } from '@lucide/svelte';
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
	{#if payload.text}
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
