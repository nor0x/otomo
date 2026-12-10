<script lang="ts">
	import { House } from '@lucide/svelte';
	import Card from '#lib/components/ui/card.svelte';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import ConnectionIndicator from '#lib/components/common/connection-indicator.svelte';
	import { t } from '#lib/i18n/t.ts';
	import type { PageProps } from './$types';

	let { data }: PageProps = $props();
	const hub = useHub();
</script>

<PageHeader title={t('overview.title')} />

<div class="mx-auto flex max-w-4xl flex-col gap-4 p-4 sm:p-6">
	<Card class="flex items-start gap-4 p-5">
		<div class="rounded-full bg-accent p-2.5 text-accent-foreground"><House class="size-5" /></div>
		<div class="flex flex-col gap-1">
			<h2 class="text-lg font-semibold" data-testid="greeting">
				{t('overview.greeting', { name: data.me?.displayName ?? '' })}
			</h2>
			<p class="text-sm text-muted-foreground">{t('overview.intro')}</p>
		</div>
	</Card>
	<div class="flex flex-wrap items-center justify-between gap-2 px-1 text-xs text-muted-foreground">
		<span data-testid="server-version">
			{t('overview.server', {
				version: data.meta?.serverVersion ?? '',
				mode: data.meta?.mode ?? ''
			})}
		</span>
		<ConnectionIndicator status={hub.status} />
	</div>
</div>
