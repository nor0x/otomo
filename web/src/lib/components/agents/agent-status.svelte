<script lang="ts">
	import type { Schemas } from '#lib/api/client.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	let { status }: { status: Schemas['AgentStatus'] } = $props();

	const colors: Record<Schemas['AgentStatus'], string> = {
		Idle: 'bg-status-idle',
		Running: 'bg-status-running',
		WaitingForInput: 'bg-status-waiting',
		Error: 'bg-status-error',
		Disabled: 'bg-status-offline'
	};
</script>

<span
	class="inline-flex items-center gap-1.5 text-xs text-muted-foreground"
	data-testid="agent-status"
	data-status={status}
>
	<span class={cn('size-2 rounded-full', colors[status])}></span>
	{t(`agents.status.${status}`)}
</span>
