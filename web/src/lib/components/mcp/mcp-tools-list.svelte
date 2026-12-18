<script lang="ts">
	import { toolHints, type McpTool } from '#lib/api/mcp.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The tools a server offers, with the risk otomo derived from their annotations (spec 13 §5.2). Descriptions come
	// from the server: shown as plain text, never as markup.

	let { tools }: { tools: McpTool[] } = $props();

	const riskClass: Record<string, string> = {
		ReadOnly: 'bg-emerald-500/15 text-emerald-700 dark:text-emerald-300',
		Write: 'bg-amber-500/15 text-amber-800 dark:text-amber-200',
		External: 'bg-sky-500/15 text-sky-700 dark:text-sky-300',
		Destructive: 'bg-destructive/15 text-destructive'
	};
</script>

{#if tools.length === 0}
	<p class="text-sm text-muted-foreground">{t('mcp.tools.none')}</p>
{:else}
	<ul class="flex flex-col divide-y rounded-md border" data-testid="mcp-tools">
		{#each tools as tool (tool.toolName)}
			<li class="flex flex-col gap-1 p-3" data-tool={tool.toolName}>
				<div class="flex flex-wrap items-center gap-2">
					<span class="font-mono text-sm font-medium">{tool.toolName}</span>
					<span class={cn('rounded px-1.5 py-0.5 text-xs', riskClass[tool.risk] ?? 'bg-muted')}>
						{t(`mcp.risk.${tool.risk}` as 'mcp.risk.Write')}
					</span>
					{#each toolHints(tool) as hint (hint)}
						<span class="rounded bg-muted px-1.5 py-0.5 font-mono text-xs">{hint}</span>
					{/each}
				</div>
				{#if tool.description}
					<p class="text-sm whitespace-pre-wrap text-muted-foreground">{tool.description}</p>
				{/if}
				<p class="font-mono text-xs text-muted-foreground">{tool.name}</p>
			</li>
		{/each}
	</ul>
{/if}
