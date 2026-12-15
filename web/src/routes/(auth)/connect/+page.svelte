<script lang="ts">
	import { page } from '$app/state';
	import { replaceState } from '$app/navigation';
	import Card from '#lib/components/ui/card.svelte';
	import ServerProfiles from '#lib/components/native/server-profiles.svelte';
	import { getBridge } from '#lib/native/index.ts';
	import { t } from '#lib/i18n/t.ts';

	// In the native apps: server profiles and pairing (spec 21). In the browser the page only says that connections
	// belong to the apps.
	const bridge = getBridge();

	// A pairing link opened in the app (otomo://pair, D42) arrives as ?pair=…: it fills in the form, never pairs by itself.
	const pairLink = $derived(page.url.searchParams.get('pair'));

	/** Drops `pair` from the address, so a reload does not fill in the form again. */
	function pairLinkUsed() {
		const url = new URL(page.url.href);
		url.searchParams.delete('pair');
		// Before the router is ready (the page's first load) this fails, and the link stays in the address.
		Promise.resolve()
			.then(() => replaceState(url.pathname + url.search, page.state))
			.catch(() => {});
	}
</script>

<svelte:head><title>{t('connect.title')}</title></svelte:head>

{#if bridge.isNative}
	<ServerProfiles
		{bridge}
		unauthorized={page.url.searchParams.get('reason') === 'unauthorized'}
		{pairLink}
		onpairlinkused={pairLinkUsed}
	/>
{:else}
	<Card class="p-6">
		<h1 class="mb-2 text-xl font-semibold">{t('connect.title')}</h1>
		<p class="text-sm text-muted-foreground">{t('connect.body')}</p>
	</Card>
{/if}
