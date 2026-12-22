<script lang="ts">
	import { ChevronRight, Terminal } from '@lucide/svelte';
	import type { ThreadEntry } from '#lib/api/threads.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import { externalGroupLabels } from './chat-items.ts';
	import EntryNote from './entry-note.svelte';

	// Consecutive events of an external CLI that otomo does not map (spec 08), collapsed into one row.

	let { entries }: { entries: ThreadEntry[] } = $props();

	let open = $state(false);
	const types = $derived(externalGroupLabels(entries));
</script>

<div class="text-xs text-muted-foreground" data-testid="external-group" data-count={entries.length}>
	<button
		type="button"
		class="flex w-full items-center gap-1.5 text-left hover:text-foreground"
		aria-expanded={open}
		onclick={() => (open = !open)}
	>
		<Terminal class="size-3.5 shrink-0" />
		<span class="truncate">{t('chat.externalGroup', { count: entries.length, types })}</span>
		<ChevronRight class={cn('size-3.5 shrink-0 transition-transform', open && 'rotate-90')} />
	</button>
	{#if open}
		<div class="mt-1 flex flex-col gap-1 border-l pl-3">
			{#each entries as entry (entry.id)}
				<EntryNote kind="external" {entry} />
			{/each}
		</div>
	{/if}
</div>
