<script lang="ts">
	import { page } from '$app/state';
	import Card from '#lib/components/ui/card.svelte';
	import ServerProfiles from '#lib/components/native/server-profiles.svelte';
	import { getBridge } from '#lib/native/index.ts';
	import { t } from '#lib/i18n/t.ts';

	// In the native apps: server profiles and pairing (spec 21). In the browser the page only says that connections
	// belong to the apps.
	const bridge = getBridge();
</script>

<svelte:head><title>{t('connect.title')}</title></svelte:head>

{#if bridge.isNative}
	<ServerProfiles {bridge} unauthorized={page.url.searchParams.get('reason') === 'unauthorized'} />
{:else}
	<Card class="p-6">
		<h1 class="mb-2 text-xl font-semibold">{t('connect.title')}</h1>
		<p class="text-sm text-muted-foreground">{t('connect.body')}</p>
	</Card>
{/if}
