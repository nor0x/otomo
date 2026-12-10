<script lang="ts">
	import Card from '#lib/components/ui/card.svelte';
	import { t } from '#lib/i18n/t.ts';
</script>

<svelte:head><title>{t('connect.title')}</title></svelte:head>

<!-- Server profiles and pairing UI come with the native apps (spec 21). -->
<Card class="p-6">
	<h1 class="mb-2 text-xl font-semibold">{t('connect.title')}</h1>
	<p class="text-sm text-muted-foreground">{t('connect.body')}</p>
</Card>
