<script lang="ts">
	import { statusTone, type SandboxStatus } from '#lib/api/sandboxes.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	let { status, stage = null }: { status: SandboxStatus | null; stage?: string | null } = $props();

	const tone = $derived(statusTone(status));
	const colors = {
		ok: 'bg-status-ok',
		busy: 'bg-status-running animate-pulse',
		idle: 'bg-status-idle',
		error: 'bg-status-error'
	};
</script>

<span
	class="inline-flex items-center gap-1.5 rounded-full border px-2 py-0.5 text-xs"
	data-testid="sandbox-state"
	data-status={status ?? 'None'}
>
	<span class={cn('size-2 rounded-full', colors[tone])} aria-hidden="true"></span>
	{t(`sandbox.status.${status ?? 'None'}`)}
	{#if stage && status === 'Provisioning'}
		<span class="text-muted-foreground">· {stage}</span>
	{/if}
</span>
