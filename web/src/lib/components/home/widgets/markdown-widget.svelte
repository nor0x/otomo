<script lang="ts">
	import Markdown from '#lib/components/markdown/markdown.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { t } from '#lib/i18n/t.ts';
	import WidgetSection from './widget-section.svelte';

	// Notes on the dashboard (spec 20 §4.1): the user's Markdown, rendered and sanitized like chat messages.

	let { title, content = '' }: { title?: string; content?: string } = $props();
</script>

<WidgetSection title={title || t('layout.widget.markdown')}>
	<Card class="flex-1 overflow-x-auto p-4" data-testid="markdown-widget">
		<Markdown source={content} />
	</Card>
</WidgetSection>
