<script lang="ts">
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import { splitBlocks } from './blocks.ts';
	import MarkdownBlock from './markdown-block.svelte';
	import './markdown.css';

	/**
	 * Streaming-safe markdown (spec 19 §5.1, UI-07): GFM, sanitized HTML, Shiki code blocks with copy, lazy KaTeX
	 * and Mermaid. While `streaming`, an unclosed code fence renders as code, and finished blocks are not re-rendered.
	 */
	let {
		source,
		streaming = false,
		class: className,
		onenhanced
	}: {
		source: string;
		streaming?: boolean;
		class?: string;
		/** Called with a promise for each block's lazy enhancement (tests wait on it). */
		onenhanced?: (done: Promise<void>) => void;
	} = $props();

	const blocks = $derived(splitBlocks(source, streaming));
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
		<MarkdownBlock raw={block.raw} open={block.open} {onenhanced} />
	{/each}
</div>
