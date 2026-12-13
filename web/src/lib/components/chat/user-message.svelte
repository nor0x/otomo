<script lang="ts">
	import { Paperclip } from '@lucide/svelte';
	import { getConnection } from '#lib/api/client.ts';
	import type { ThreadEntry, UserMessagePayload } from '#lib/api/threads.ts';
	import { t } from '#lib/i18n/t.ts';
	import { formatBytes } from './format.ts';

	let { entry }: { entry: ThreadEntry } = $props();

	const payload = $derived(entry.payload as UserMessagePayload);
	const fileUrl = (id: string, download = false) =>
		`${getConnection().baseUrl}/api/files/${id}${download ? '?download=true' : ''}`;
</script>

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
						<a href={fileUrl(file.fileId)} target="_blank" rel="noopener noreferrer">
							<img
								src={fileUrl(file.fileId)}
								alt={file.fileName}
								class="max-h-48 max-w-64 rounded-lg border object-cover"
								loading="lazy"
							/>
						</a>
					{:else}
						<a
							href={fileUrl(file.fileId, true)}
							class="inline-flex items-center gap-1.5 rounded-md border bg-surface px-2 py-1 text-xs hover:bg-muted"
							data-testid="attachment-chip"
						>
							<Paperclip class="size-3.5" />
							<span class="max-w-48 truncate">{file.fileName}</span>
							<span class="text-muted-foreground">{formatBytes(file.sizeBytes)}</span>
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
			{payload.text}
		</div>
	{/if}
</div>
