<script lang="ts">
	import type { ConfigIssue } from '#lib/api/agents.ts';
	import { cn } from '#lib/utils.ts';

	let { issues, warning = false }: { issues: ConfigIssue[]; warning?: boolean } = $props();
</script>

{#each issues as issue (`${issue.field}:${issue.code}`)}
	<p
		class={cn('text-xs', warning ? 'text-status-waiting' : 'text-destructive')}
		data-code={issue.code}
	>
		{issue.message}
	</p>
{/each}
