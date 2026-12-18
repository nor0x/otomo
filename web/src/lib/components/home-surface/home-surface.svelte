<script lang="ts">
	import type { Snippet } from 'svelte';
	import { mode } from 'mode-watcher';
	import type { ResolvedTheme } from '#lib/api/home.ts';
	import { getConnection } from '#lib/api/client.ts';
	import { assetPaths, loadAssets, replaceAssets, revokeAssets } from '#lib/home/assets.ts';
	import { surfaceTheme } from '#lib/home/surface.ts';
	import { preferences } from '#lib/state/preferences.svelte.ts';

	// The home surface (spec 26 §3, §6.1, D70): the element a design renders in. The theme's tokens are custom
	// properties on it, its background and pack fonts apply to it, and the server's sanitized CSS — every selector
	// scoped to `[data-home-surface]` — goes into a style element inside it. `contain: layout paint style` and
	// `isolation: isolate` keep everything a design draws inside it, `position: fixed` included; the rail, dialogs
	// and the connection indicator are outside it.

	let {
		theme,
		css = '',
		children
	}: { theme: ResolvedTheme | null | undefined; css?: string; children: Snippet } = $props();

	let element = $state<HTMLDivElement>();
	const applied = $derived(surfaceTheme(theme, mode.current === 'dark'));
	const still = $derived(preferences.appearance.avatarMotion === 'still');

	// Asset URLs: server URLs in the browser, blob: URLs in native apps (D60).
	let assets = $state<ReadonlyMap<string, string>>(new Map());
	$effect(() => {
		const paths = assetPaths([css, applied.background, applied.fontFaces]);
		let current: Map<string, string> | null = null;
		let cancelled = false;
		void loadAssets(paths, getConnection()).then((urls) => {
			if (cancelled) return revokeAssets(urls);
			current = urls;
			assets = urls;
		});
		return () => {
			cancelled = true;
			if (current) revokeAssets(current);
		};
	});

	// Tokens as custom properties, set one by one so that no value is parsed as more than one declaration.
	$effect(() => {
		const node = element;
		if (!node) return;
		const properties = applied.properties;
		for (const [name, value] of properties) node.style.setProperty(name, value);
		return () => {
			for (const [name] of properties) node.style.removeProperty(name);
		};
	});

	// The style element: pack fonts first, then the server's CSS. Text content, never parsed as HTML.
	$effect(() => {
		const node = element;
		if (!node) return;
		const text = replaceAssets([applied.fontFaces, css].filter(Boolean).join('\n'), assets);
		if (!text) return;
		const style = document.createElement('style');
		style.dataset.homeCss = '';
		style.textContent = text;
		node.prepend(style);
		return () => style.remove();
	});
</script>

<div
	bind:this={element}
	class="home-surface"
	data-home-surface
	data-home-scheme={applied.scheme ?? undefined}
	data-home-font-body={applied.fonts.body ? '' : undefined}
	data-home-font-heading={applied.fonts.heading ? '' : undefined}
	data-home-font-mono={applied.fonts.mono ? '' : undefined}
	data-home-still={still ? '' : undefined}
	data-testid="home-surface"
	style:background={applied.background ? replaceAssets(applied.background, assets) : undefined}
>
	{@render children()}
</div>
