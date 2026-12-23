<script lang="ts">
	import { fetchArtifactResource } from '#lib/api/artifacts.ts';
	import { getConnection } from '#lib/api/client.ts';
	import type { Snippet } from 'svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// An image the server serves by URL (`/api/files/{id}`: chat attachments, tool screenshots).
	// In the browser the <img> loads it with the session cookie, and a click opens it in a new tab.
	// Native apps authenticate with a bearer token, which an <img> cannot send, and the bundled SPA's
	// policy admits only `blob:` and `data:` images (D38). So there it is fetched with the token into an
	// object URL, revoked when the component goes. A click opens it in a dialog: a new window would go
	// to the system browser, which has no token (spec 21 §11).
	// An image that does not load shows `fallback`, or a box that says so.

	let {
		url,
		alt,
		class: className,
		fallback
	}: {
		url: string;
		alt: string;
		class?: string;
		fallback?: Snippet;
	} = $props();

	const usesToken = !!getConnection().token;
	let src = $state<string | null>(null);
	let failed = $state(false);
	let open = $state(false);

	$effect(() => {
		const target = url;
		failed = false;
		if (!usesToken) return;
		let objectUrl: string | null = null;
		let gone = false;
		src = null;
		fetchArtifactResource(target)
			.then((response) => response.blob())
			.then((blob) => {
				if (gone) return;
				src = objectUrl = URL.createObjectURL(blob);
			})
			.catch(() => {
				if (!gone) failed = true;
			});
		return () => {
			gone = true;
			if (objectUrl) URL.revokeObjectURL(objectUrl);
		};
	});
</script>

{#if failed && fallback}
	{@render fallback()}
{:else if !usesToken && !failed}
	<a href={url} target="_blank" rel="noopener noreferrer">
		<img src={url} {alt} class={className} loading="lazy" onerror={() => (failed = true)} />
	</a>
{:else if src}
	<button
		type="button"
		class="rounded-lg focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
		aria-label={t('files.image.enlarge', { name: alt })}
		onclick={() => (open = true)}
	>
		<img {src} {alt} class={className} />
	</button>
	<Dialog bind:open title={alt} class="top-[5vh] max-w-[min(95vw,64rem)] p-2">
		<img {src} {alt} class="mx-auto max-h-[85vh] max-w-full object-contain" />
	</Dialog>
{:else}
	<span
		role="img"
		aria-label={alt}
		aria-busy={!failed}
		class={cn('flex size-24 items-center justify-center rounded-lg border bg-muted', className)}
		data-status={failed ? 'failed' : 'loading'}
	>
		{#if failed}
			<span class="px-2 text-center text-xs text-muted-foreground">{t('files.image.failed')}</span>
		{/if}
	</span>
{/if}
