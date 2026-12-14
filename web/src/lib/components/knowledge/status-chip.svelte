<script lang="ts">
	import { LoaderCircle } from '@lucide/svelte';
	import type { KnowledgeBaseStatus, KnowledgeDocumentStatus } from '#lib/api/knowledge.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The status of a document (ingestion phase) or of a knowledge base (spec 11 §7).
	let {
		status,
		kind = 'document',
		title,
		class: className
	}: {
		status: KnowledgeDocumentStatus | KnowledgeBaseStatus;
		kind?: 'document' | 'base';
		title?: string;
		class?: string;
	} = $props();

	const label = $derived(
		kind === 'document'
			? t(`knowledge.documentStatus.${status as KnowledgeDocumentStatus}`)
			: t(`knowledge.baseStatus.${status as KnowledgeBaseStatus}`)
	);
	const busy = $derived(
		kind === 'document' ? !['Ready', 'Failed'].includes(status) : status === 'Indexing'
	);
	const tone = $derived(
		status === 'Ready'
			? 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-300'
			: status === 'Failed' || status === 'Error'
				? 'bg-destructive/15 text-destructive'
				: status === 'NeedsReindex'
					? 'bg-amber-500/15 text-amber-700 dark:text-amber-300'
					: 'bg-sky-500/15 text-sky-700 dark:text-sky-300'
	);
</script>

<span
	class={cn(
		'inline-flex items-center gap-1 rounded-full px-2 py-0.5 text-xs font-medium whitespace-nowrap',
		tone,
		className
	)}
	{title}
	data-testid="knowledge-status"
	data-status={status}
>
	{#if busy}<LoaderCircle class="size-3 animate-spin" />{/if}
	{label}
</span>
