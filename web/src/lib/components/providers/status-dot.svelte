<script lang="ts">
	import { connectionStatus, type ProviderConnection } from '#lib/api/providers.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import { statusColors, statusLabel } from './provider-ui.ts';

	let { connection }: { connection: ProviderConnection } = $props();
	const status = $derived(connectionStatus(connection));
	const label = $derived(
		status === 'error' && connection.lastTestError
			? `${t(statusLabel(status))}: ${connection.lastTestError}`
			: t(statusLabel(status))
	);
</script>

<span
	class={cn('inline-block size-2.5 shrink-0 rounded-full', statusColors[status])}
	role="img"
	aria-label={label}
	title={label}
	data-testid="provider-status"
	data-status={status}
></span>
