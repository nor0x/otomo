<script lang="ts">
	import { Inbox } from '@lucide/svelte';
	import Card from '#lib/components/ui/card.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Inbox summary on the overview (spec 17 §7): how many questions and approvals wait, with a link to the inbox.

	let { count, title }: { count: number; title?: string } = $props();
</script>

<a href="/inbox" class="block" data-testid="inbox-summary" data-count={count}>
	<Card class="flex items-center gap-3 p-4 hover:bg-muted/50">
		<Inbox class={count ? 'size-5 text-status-waiting' : 'size-5 text-muted-foreground'} />
		<div class="flex min-w-0 flex-col">
			<span class="text-sm font-medium">{title || t('overview.inbox')}</span>
			<span class="text-xs text-muted-foreground">
				{count ? t('overview.inboxWaiting', { count }) : t('overview.inboxEmpty')}
			</span>
		</div>
	</Card>
</a>
