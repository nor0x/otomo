<script lang="ts">
	import { getConnection } from '#lib/api/client.ts';
	import { designContext, stringOption } from '#lib/home/block-context.ts';
	import { loadAssets, revokeAssets } from '#lib/home/assets.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';

	// `image` (spec 26 §5.4): an image of the design's pack (`src: "asset:assets/…"`).

	let { options = {} }: { options?: Record<string, unknown> } = $props();
	const design = designContext();
	const path = $derived(design.assets[(stringOption(options, 'src') ?? '').replace(/^asset:/, '')]);
	const fit = $derived(
		['cover', 'contain', 'fill', 'none'].includes(String(options.fit))
			? String(options.fit)
			: 'contain'
	);
	let url = $state<string | null>(null);

	$effect(() => {
		if (!path) return;
		let loaded: Map<string, string> | null = null;
		let cancelled = false;
		void loadAssets([path], getConnection()).then((urls) => {
			if (cancelled) return revokeAssets(urls);
			loaded = urls;
			url = urls.get(path) ?? null;
		});
		return () => {
			cancelled = true;
			if (loaded) revokeAssets(loaded);
		};
	});
</script>

{#if !path}
	<BlockNote kind="notFound">{t('home.image.notFound')}</BlockNote>
{:else if url}
	<img
		src={url}
		alt={stringOption(options, 'alt') ?? ''}
		class="h-full w-full"
		style:object-fit={fit}
		data-testid="home-image"
	/>
{/if}
