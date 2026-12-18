<script lang="ts">
	import { ExternalLink } from '@lucide/svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t } from '#lib/i18n/t.ts';

	// The `openUrl` intent (spec 26 §6.6): the full URL and its domain, then [Open] [Cancel]. Only `https:` links open,
	// in a new tab without opener or referrer.

	let { url = $bindable(null) }: { url?: string | null } = $props();

	const parsed = $derived.by(() => {
		if (!url) return null;
		try {
			const value = new URL(url);
			return value.protocol === 'https:' ? value : null;
		} catch {
			return null;
		}
	});

	function openLink() {
		if (parsed) window.open(parsed.href, '_blank', 'noopener,noreferrer');
		url = null;
	}
</script>

<Dialog
	bind:open={() => url !== null, (value) => (!value ? (url = null) : undefined)}
	title={t('home.openUrl.title')}
	class="flex flex-col gap-3 p-5"
>
	<div data-testid="home-open-url" class="flex flex-col gap-3">
		<h2 class="flex items-center gap-2 text-base font-semibold">
			<ExternalLink class="size-4" />{t('home.openUrl.title')}
		</h2>
		{#if parsed}
			<p class="text-sm">{t('home.openUrl.body', { domain: parsed.hostname })}</p>
			<p
				class="rounded-md bg-muted p-2 font-mono text-xs break-all"
				data-testid="home-open-url-href"
			>
				{parsed.href}
			</p>
		{:else}
			<p class="text-sm text-destructive">{t('home.openUrl.invalid')}</p>
		{/if}
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (url = null)}>{t('common.cancel')}</Button>
			{#if parsed}<Button onclick={openLink}>{t('home.openUrl.open')}</Button>{/if}
		</div>
	</div>
</Dialog>
