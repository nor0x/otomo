<script lang="ts">
	import { page } from '$app/state';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
</script>

<div class="flex min-h-dvh flex-col items-center justify-center gap-4 p-6 text-center">
	<h1 class="text-xl font-semibold">{t('error.title')}</h1>
	<p class="max-w-md text-sm text-muted-foreground">
		{page.status === 503 ? t('error.network') : (page.error?.message ?? '')}
	</p>
	<Button onclick={() => location.reload()}>{t('common.retry')}</Button>
</div>
