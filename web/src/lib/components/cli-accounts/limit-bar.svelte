<script lang="ts">
	import { usedPercent, windowTone, type LimitWindow } from '#lib/api/cli-accounts.ts';
	import { ago, formatDateTime, formatNumber } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// One plan-limit window (spec 28 §7): label, used share, when it resets (the absolute time on hover) and a bar
	// colored by its state. `compact` is the one-line form of the harness section and the composer notice.

	let {
		window,
		warnAtPercent = 90,
		compact = false,
		now = Date.now()
	}: {
		window: LimitWindow;
		warnAtPercent?: number;
		compact?: boolean;
		now?: number;
	} = $props();

	const percent = $derived(usedPercent(window));
	const tone = $derived(windowTone(window, warnAtPercent));
	const known = $derived(window.usedPercent !== null && window.usedPercent !== undefined);
	const resets = $derived(
		window.resetsAt && Date.parse(window.resetsAt) > now
			? t('cliAccounts.limit.resets', { when: ago(window.resetsAt, now) })
			: null
	);
</script>

<div
	class={cn('flex min-w-0 flex-col', compact ? 'gap-1' : 'gap-1.5')}
	data-testid="limit-bar"
	data-key={window.key}
	data-tone={tone}
>
	<div class="flex min-w-0 items-baseline justify-between gap-2 text-xs">
		<span class="truncate font-medium">{window.label}</span>
		<span class="shrink-0 text-muted-foreground tabular-nums">
			{#if tone === 'reached'}
				<span class="text-status-error">{t('cliAccounts.limit.reached')}</span>
			{:else if known}
				{t('cliAccounts.limit.used', { percent: formatNumber(Math.round(percent)) })}
			{/if}
			{#if resets}
				<span title={formatDateTime(window.resetsAt!)}>· {resets}</span>
			{/if}
		</span>
	</div>
	<div
		class={cn('w-full overflow-hidden rounded-full bg-muted', compact ? 'h-1' : 'h-1.5')}
		role="meter"
		aria-label={window.label}
		aria-valuemin={0}
		aria-valuemax={100}
		aria-valuenow={Math.round(percent)}
	>
		<div
			class={cn(
				'h-full rounded-full transition-[width]',
				tone === 'reached' && 'bg-status-error',
				tone === 'warning' && 'bg-status-waiting',
				tone === 'ok' && 'bg-status-ok'
			)}
			style:width="{percent}%"
		></div>
	</div>
</div>
