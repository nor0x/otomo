<script lang="ts">
	import { ChartColumn } from '@lucide/svelte';
	import Card from '#lib/components/ui/card.svelte';
	import type { UsageRange } from '#lib/state/layout.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import WidgetSection from './widget-section.svelte';

	// Usage over a range (spec 20 §4.1). The numbers come with usage tracking (spec 18 OB-05, wired by OB-07); until
	// then the widget says so (spec 20 §9.1).

	let { title, range = '7d' }: { title?: string; range?: UsageRange } = $props();
</script>

<WidgetSection title={title || t('layout.widget.usage')}>
	<Card class="flex flex-1 items-start gap-3 p-4" data-testid="usage-widget" data-range={range}>
		<ChartColumn class="size-5 shrink-0 text-muted-foreground" />
		<div class="flex min-w-0 flex-col gap-1">
			<span class="text-sm font-medium">{t(`layout.usage.range.${range}`)}</span>
			<span class="text-xs text-muted-foreground">{t('layout.usage.unavailable')}</span>
		</div>
	</Card>
</WidgetSection>
