<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import {
		listMcpTools,
		mcpQueryKeys,
		type McpTool,
		type ToolApprovalOverride
	} from '#lib/api/mcp.ts';
	import { t } from '#lib/i18n/t.ts';

	// The tools of one bound server: checkboxes for AllowedTools (null = all, also tools added later) and, with
	// approvals, a per-tool override.

	let {
		serverId,
		allowedTools = $bindable(),
		overrides = $bindable(),
		approvals
	}: {
		serverId: string;
		allowedTools: string[] | null | undefined;
		overrides: Record<string, ToolApprovalOverride>;
		approvals: boolean;
	} = $props();

	const values: ToolApprovalOverride[] = ['Inherit', 'AlwaysAsk', 'NeverAsk'];
	const tools = createQuery(() => ({
		queryKey: mcpQueryKeys.tools(serverId),
		queryFn: () => listMcpTools(serverId)
	}));

	const all = $derived(allowedTools == null);

	function allowed(tool: McpTool) {
		return all || (allowedTools ?? []).includes(tool.toolName);
	}

	function setAll(on: boolean) {
		allowedTools = on ? null : [];
	}

	function toggle(tool: McpTool, on: boolean) {
		const names = (tools.data ?? []).map((x) => x.toolName);
		const current = all ? names : (allowedTools ?? []);
		allowedTools = on ? [...current, tool.toolName] : current.filter((n) => n !== tool.toolName);
	}

	function setOverride(name: string, value: ToolApprovalOverride) {
		const next = { ...overrides };
		if (value === 'Inherit') delete next[name];
		else next[name] = value;
		overrides = next;
	}
</script>

<div class="ml-7 flex flex-col gap-1" data-testid="mcp-tool-rows">
	{#if tools.isError}
		<p role="alert" class="text-xs text-destructive">{tools.error?.message}</p>
	{:else if !tools.data}
		<p class="text-xs text-muted-foreground">{t('common.loading')}</p>
	{:else if tools.data.length === 0}
		<p class="text-xs text-muted-foreground">{t('agents.mcp.noTools')}</p>
	{:else}
		<label class="flex items-center gap-2 text-sm">
			<input
				type="checkbox"
				class="accent-primary"
				checked={all}
				onchange={(e) => setAll(e.currentTarget.checked)}
			/>
			{t('agents.mcp.allTools')}
		</label>
		{#each tools.data as tool (tool.toolName)}
			<div
				class="flex items-center gap-3 rounded-md px-2 py-1 hover:bg-muted/40"
				data-tool={tool.toolName}
			>
				<label class="flex min-w-0 flex-1 items-start gap-2">
					<input
						type="checkbox"
						class="mt-0.5 accent-primary"
						checked={allowed(tool)}
						disabled={all}
						onchange={(e) => toggle(tool, e.currentTarget.checked)}
						aria-label={tool.toolName}
					/>
					<span class="flex min-w-0 flex-col">
						<span class="font-mono text-sm">{tool.toolName}</span>
						{#if tool.description}
							<span class="truncate text-xs text-muted-foreground">{tool.description}</span>
						{/if}
					</span>
				</label>
				<span class="text-xs text-muted-foreground">
					{t(`mcp.risk.${tool.risk}` as 'mcp.risk.Write')}
				</span>
				{#if approvals}
					<select
						class="h-8 rounded-md border border-input bg-surface px-2 text-xs shadow-xs"
						aria-label={t('agents.mcp.override', { tool: tool.toolName })}
						value={overrides[tool.name] ?? 'Inherit'}
						onchange={(e) => setOverride(tool.name, e.currentTarget.value as ToolApprovalOverride)}
					>
						{#each values as value (value)}
							<option {value}>{t(`agents.approvals.override.${value}`)}</option>
						{/each}
					</select>
				{/if}
			</div>
		{/each}
	{/if}
</div>
