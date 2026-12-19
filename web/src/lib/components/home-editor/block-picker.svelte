<script lang="ts">
	import { Search } from '@lucide/svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import type { PickableBlock } from '#lib/home/grid-edit.ts';
	import { t } from '#lib/i18n/t.ts';

	// The grid editor's block picker (spec 26 §6.4): built-in blocks and the local pack's script blocks, searchable
	// by title, name and description.

	let {
		open = $bindable(false),
		blocks,
		onpick
	}: { open?: boolean; blocks: PickableBlock[]; onpick: (block: PickableBlock) => void } = $props();

	let query = $state('');
	const shown = $derived.by(() => {
		const q = query.trim().toLowerCase();
		if (!q) return blocks;
		return blocks.filter((b) =>
			[b.type, b.title, b.description].some((text) => text.toLowerCase().includes(q))
		);
	});

	function pick(block: PickableBlock) {
		onpick(block);
		open = false;
		query = '';
	}
</script>

<Dialog bind:open title={t('homeEditor.picker.title')} class="flex max-h-[75vh] flex-col">
	<div class="flex flex-col gap-3 border-b p-4">
		<h2 class="text-base font-semibold">{t('homeEditor.picker.title')}</h2>
		<label class="relative">
			<span class="sr-only">{t('homeEditor.picker.search')}</span>
			<Search class="absolute top-2.5 left-2.5 size-4 text-muted-foreground" aria-hidden="true" />
			<Input
				class="pl-8"
				placeholder={t('homeEditor.picker.search')}
				bind:value={query}
				data-testid="home-block-search"
			/>
		</label>
	</div>
	<ul class="flex min-h-0 flex-col gap-1 overflow-y-auto p-2" data-testid="home-block-picker">
		{#each shown as block (block.type)}
			<li>
				<button
					type="button"
					class="flex w-full flex-col gap-0.5 rounded-md px-3 py-2 text-left hover:bg-muted focus-visible:bg-muted"
					data-type={block.type}
					onclick={() => pick(block)}
				>
					<span class="text-sm font-medium">{block.title}</span>
					{#if block.description}
						<span class="text-xs text-muted-foreground">{block.description}</span>
					{/if}
					<span class="font-mono text-[11px] text-muted-foreground">
						{block.type}{block.data.length ? ` · ${block.data.join(', ')}` : ''}
					</span>
				</button>
			</li>
		{:else}
			<li class="px-3 py-6 text-center text-sm text-muted-foreground">
				{t('homeEditor.picker.none')}
			</li>
		{/each}
	</ul>
</Dialog>
