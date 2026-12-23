<script lang="ts">
	import type { MessageImage } from '#lib/api/threads.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import type { OpenUiAction } from '#lib/openui/actions.ts';
	import { loadOpenUiBlock, openUiBlock, type MarkdownOpenUi } from '#lib/openui/embed.ts';
	import { splitBlocks } from './blocks.ts';
	import MarkdownBlock from './markdown-block.svelte';
	import './markdown.css';

	/**
	 * Streaming-safe markdown (spec 19 §5.1, UI-07): GFM, sanitized HTML, Shiki code blocks with copy, lazy KaTeX
	 * and Mermaid. While `streaming`, an unclosed code fence renders as code, and finished blocks are not re-rendered.
	 * With `openui`, `openui` fences render as UIs (spec 27 §6.1). `images` are the server's copies of the workspace
	 * images the text shows (spec 19 §6.3).
	 */
	let {
		source,
		streaming = false,
		openui,
		images,
		class: className,
		onenhanced
	}: {
		source: string;
		streaming?: boolean;
		openui?: MarkdownOpenUi;
		images?: MessageImage[];
		class?: string;
		/** Called with a promise for each block's lazy enhancement (tests wait on it). */
		onenhanced?: (done: Promise<void>) => void;
	} = $props();

	const blocks = $derived(splitBlocks(source, streaming));
	let OpenUiBlock = $state(openUiBlock());
	$effect(() => {
		if (!OpenUiBlock && openui && blocks.some((b) => b.openui)) {
			void loadOpenUiBlock().then((component) => (OpenUiBlock = component));
		}
	});
	let root: HTMLElement | undefined = $state();

	// Copy buttons of code blocks, by delegation (the buttons are part of the rendered HTML).
	$effect(() => {
		const el = root;
		if (!el) return;
		const onclick = (event: MouseEvent) => {
			const button = (event.target as HTMLElement).closest<HTMLButtonElement>('[data-copy]');
			if (!button || !el.contains(button)) return;
			const code = button.closest('.md-code')?.querySelector('pre')?.textContent ?? '';
			void navigator.clipboard?.writeText(code).then(() => {
				button.textContent = t('markdown.copied');
				setTimeout(() => (button.textContent = t('markdown.copy')), 1500);
			});
		};
		el.addEventListener('click', onclick);
		return () => el.removeEventListener('click', onclick);
	});
</script>

<div bind:this={root} class={cn('md', className)} data-testid="markdown">
	{#each blocks as block, index (index)}
		{#if block.openui && openui}
			{@const ui = block.openui}
			<div class="md-openui my-3">
				{#if OpenUiBlock}
					<OpenUiBlock
						source={ui.program}
						streaming={streaming && block.open}
						aborted={openui.aborted}
						stateKey={openui.stateKey?.(ui.index) ?? null}
						onaction={openui.onaction &&
							((action: OpenUiAction) => openui.onaction?.(ui.index, action))}
						onsave={openui.onsave && (() => openui.onsave?.(ui.index, ui.program))}
					/>
				{:else}
					<div
						class="h-24 animate-pulse rounded-lg border bg-muted/40 motion-reduce:animate-none"
						role="status"
						aria-label={t('openui.loading')}
						data-testid="openui-loading"
					></div>
				{/if}
			</div>
		{:else}
			<MarkdownBlock raw={block.raw} open={block.open} {images} {onenhanced} />
		{/if}
	{/each}
</div>
