<script lang="ts">
	import type { MessageImage } from '#lib/api/threads.ts';
	import { enhance } from './enhance.ts';
	import { renderMarkdown } from './render.ts';
	import { mountWorkspaceImages } from './workspace-images.ts';

	/** One top-level markdown block; re-renders only when its own text changes. */
	let {
		raw,
		open = false,
		images,
		onenhanced
	}: {
		raw: string;
		open?: boolean;
		images?: MessageImage[];
		onenhanced?: (done: Promise<void>) => void;
	} = $props();

	const html = $derived(renderMarkdown(raw));
	let root: HTMLElement | undefined = $state();

	$effect(() => {
		void html; // after each render of new HTML
		if (!root) return;
		const done = enhance(root, open); // not inside `onenhanced?.()`: that would skip it without a listener
		onenhanced?.(done);
	});

	$effect(() => {
		void html;
		if (root && images?.length) return mountWorkspaceImages(root, images);
	});
</script>

<!-- eslint-disable-next-line svelte/no-at-html-tags -- sanitized by DOMPurify in renderMarkdown (spec 19 §8) -->
<div bind:this={root} class="md-block" data-open={open || undefined}>{@html html}</div>
