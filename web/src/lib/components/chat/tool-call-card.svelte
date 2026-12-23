<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { preferences } from '#lib/state/preferences.svelte.ts';
	import {
		Ban,
		BookOpen,
		Check,
		ChevronRight,
		CircleDashed,
		CircleSlash,
		Clock,
		FilePen,
		FileText,
		FolderTree,
		Globe,
		ListChecks,
		LoaderCircle,
		MessageCircleQuestion,
		Search,
		SquareTerminal,
		Wrench,
		X
	} from '@lucide/svelte';
	import type { Component } from 'svelte';
	import { getConnection } from '#lib/api/client.ts';
	import ServerImage from '#lib/components/common/server-image.svelte';
	import { formatDuration } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import {
		browserUrl,
		citationSource,
		knowledgeCitations,
		prettyArguments,
		resultImages,
		resultText,
		summarizeArguments,
		type ToolCallView
	} from './chat-items.ts';

	let { call, nested = false }: { call: ToolCallView; nested?: boolean } = $props();

	// Detailed tool cards (chat preference, spec 20) start expanded.
	let toggled = $state<boolean | null>(null);
	const open = $derived(toggled ?? preferences.chat.toolCards === 'detailed');

	const icons: Record<string, Component> = {
		shell: SquareTerminal,
		read_file: FileText,
		write_file: FilePen,
		edit_file: FilePen,
		list_files: FolderTree,
		search_files: Search,
		web_fetch: Globe,
		update_plan: ListChecks,
		wait: Clock,
		ask_user: MessageCircleQuestion,
		knowledge_search: BookOpen
	};
	const Icon = $derived(icons[call.name] ?? (call.name.startsWith('browser_') ? Globe : Wrench));
	// Browser tools show the page they worked on (spec 10 §7).
	const pageUrl = $derived(browserUrl(call));
	const summary = $derived(pageUrl ?? summarizeArguments(call.name, call.argumentsJson));
	const images = $derived(resultImages(call.result));
	const text = $derived(call.result ? resultText(call.result, false) : '');
	const fileUrl = (id: string) => `${getConnection().baseUrl}/api/files/${id}`;
	const busy = $derived(call.status === 'Running' || call.status === 'AwaitingApproval');
	// knowledge_search lists its hits by title (spec 11 §7).
	const hits = $derived(call.name === 'knowledge_search' ? knowledgeCitations(call.result) : []);
</script>

<div
	class={cn('rounded-lg text-sm', !nested && 'border bg-surface')}
	data-testid="tool-call"
	data-tool={call.name}
	data-status={call.status}
>
	<button
		type="button"
		class="flex w-full min-w-0 items-center gap-2 rounded-lg px-3 py-2 text-left hover:bg-muted/50"
		aria-expanded={open}
		onclick={() => (toggled = !open)}
	>
		<ChevronRight
			class={cn(
				'size-3.5 shrink-0 text-muted-foreground transition-transform',
				open && 'rotate-90'
			)}
		/>
		<Icon class="size-4 shrink-0 text-muted-foreground" />
		<span class="min-w-0 truncate font-medium" title={call.name}>
			{call.name || t('chat.tool.unknown')}
		</span>
		<span class="min-w-0 flex-1 truncate font-mono text-xs text-muted-foreground" title={summary}>
			{call.progress ?? summary}
		</span>
		{#if call.durationMs !== null}
			<span class="shrink-0 text-xs text-muted-foreground tabular-nums">
				{formatDuration(call.durationMs)}
			</span>
		{/if}
		<span class="shrink-0" title={t(`chat.tool.status.${call.status}`)}>
			{#if busy}
				<LoaderCircle class="size-4 animate-spin text-status-running motion-reduce:animate-none" />
			{:else if call.status === 'Succeeded'}
				<Check class="size-4 text-status-ok" />
			{:else if call.status === 'Failed'}
				<X class="size-4 text-destructive" />
			{:else if call.status === 'Denied'}
				<Ban class="size-4 text-destructive" />
			{:else if call.status === 'Interrupted' || call.status === 'Cancelled'}
				<CircleSlash class="size-4 text-muted-foreground" />
			{:else}
				<CircleDashed class="size-4 text-muted-foreground" />
			{/if}
			<span class="sr-only">{t(`chat.tool.status.${call.status}`)}</span>
		</span>
	</button>
	{#if hits.length}
		<ol class="flex flex-col gap-0.5 px-3 pb-2 pl-9 text-xs" data-testid="knowledge-hits">
			{#each hits as hit (hit.n)}
				<li class="truncate text-muted-foreground" title={citationSource(hit)}>
					<span class="font-mono">[{hit.n}]</span>
					{citationSource(hit)}
				</li>
			{/each}
		</ol>
	{/if}
	{#if open}
		<div class="flex flex-col gap-2 border-t px-3 py-2" data-testid="tool-call-details">
			<div>
				<div class="mb-1 text-xs font-medium text-muted-foreground">{t('chat.tool.arguments')}</div>
				<pre
					{@attach scrollable}
					class="max-h-64 overflow-auto rounded-md bg-muted p-2 font-mono text-xs whitespace-pre-wrap">{prettyArguments(
						call.argumentsJson
					)}</pre>
			</div>
			<div>
				<div class="mb-1 text-xs font-medium text-muted-foreground">{t('chat.tool.result')}</div>
				{#if call.result}
					{#if text || !images.length}
						<pre
							{@attach scrollable}
							class="max-h-80 overflow-auto rounded-md bg-muted p-2 font-mono text-xs whitespace-pre-wrap"
							data-testid="tool-result">{text}</pre>
					{/if}
					{#if images.length}
						<!-- Only in the open card, so a collapsed one stays compact and loads nothing. -->
						<div class="mt-2 flex flex-wrap gap-2" data-testid="tool-images">
							{#each images as image (image.fileId)}
								<ServerImage
									url={fileUrl(image.fileId)}
									alt={pageUrl ? t('chat.tool.screenshotOf', { url: pageUrl }) : image.fileName}
									class="max-h-60 max-w-full rounded-md border object-contain"
								>
									{#snippet fallback()}
										<span class="font-mono text-xs text-muted-foreground">[{image.fileName}]</span>
									{/snippet}
								</ServerImage>
							{/each}
						</div>
					{/if}
					{#if call.result.isTruncated}
						<p class="mt-1 text-xs text-muted-foreground">{t('chat.tool.truncated')}</p>
					{/if}
				{:else}
					<p class="text-xs text-muted-foreground">{t('chat.tool.noResult')}</p>
				{/if}
			</div>
		</div>
	{/if}
</div>
