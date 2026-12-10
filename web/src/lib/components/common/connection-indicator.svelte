<script lang="ts">
	import type { HubStatus } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	let { status, compact = false }: { status: HubStatus; compact?: boolean } = $props();

	const color = $derived(
		status === 'connected'
			? 'bg-status-ok'
			: status === 'reconnecting'
				? 'bg-status-waiting animate-pulse'
				: 'bg-status-offline'
	);
</script>

<div
	class="flex items-center gap-2 text-xs text-muted-foreground"
	role="status"
	aria-live="polite"
	data-testid="connection-indicator"
	data-status={status}
	title={t(`connection.${status}`)}
>
	<span class={cn('size-2 shrink-0 rounded-full', color)} aria-hidden="true"></span>
	<span class={compact ? 'sr-only' : ''}>{t(`connection.${status}`)}</span>
</div>
