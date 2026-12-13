<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import IssueList from './issue-list.svelte';
	import McpToolRows from './mcp-tool-rows.svelte';
	import { issuesFor, type AgentConfig, type ConfigIssue } from '#lib/api/agents.ts';
	import { listMcpServers, mcpQueryKeys } from '#lib/api/mcp.ts';
	import { t } from '#lib/i18n/t.ts';

	// Agent editor → MCP servers (spec 13 §7): bind servers, pick their tools (none picked = all), and set a per-tool
	// approval override. Overrides are keyed by the tool name the agent sees (`mcp__server__tool`).

	let {
		config = $bindable(),
		approvals,
		errors = [],
		warnings = []
	}: {
		config: AgentConfig;
		approvals: boolean;
		errors?: ConfigIssue[];
		warnings?: ConfigIssue[];
	} = $props();

	const servers = createQuery(() => ({ queryKey: mcpQueryKeys.all, queryFn: listMcpServers }));

	const known = $derived(new Set((servers.data ?? []).map((s) => s.id)));
	const missing = $derived(
		config.mcpServers.filter((b) => servers.isSuccess && !known.has(b.mcpServerId)).length
	);

	function bound(id: string) {
		return config.mcpServers.findIndex((b) => b.mcpServerId === id);
	}

	function toggle(id: string, on: boolean) {
		config.mcpServers = on
			? [...config.mcpServers, { mcpServerId: id, allowedTools: null }]
			: config.mcpServers.filter((b) => b.mcpServerId !== id);
	}
</script>

<div class="flex flex-col gap-4" data-testid="section-mcp">
	<p class="text-sm text-muted-foreground">
		{t('agents.mcp.help')}
		<a href="/settings/mcp" class="underline">{t('agents.mcp.manage')}</a>
	</p>
	<IssueList issues={issuesFor(errors, 'mcpServers')} />
	<IssueList issues={issuesFor(warnings, 'mcpServers')} />
	{#if servers.isError}
		<p role="alert" class="text-sm text-destructive">{servers.error?.message}</p>
	{:else if servers.data}
		{#if servers.data.length === 0}
			<p class="text-sm text-muted-foreground">{t('agents.mcp.none')}</p>
		{/if}
		<ul class="flex flex-col divide-y rounded-md border">
			{#each servers.data as server (server.id)}
				{@const index = bound(server.id)}
				<li class="flex flex-col gap-2 p-3" data-server={server.name}>
					<label class="flex cursor-pointer items-start gap-3">
						<input
							type="checkbox"
							class="mt-1 accent-primary"
							checked={index >= 0}
							onchange={(e) => toggle(server.id, e.currentTarget.checked)}
							aria-label={server.name}
						/>
						<span class="flex min-w-0 flex-col gap-0.5">
							<span class="flex flex-wrap items-center gap-2">
								<span class="font-mono text-sm font-medium">{server.name}</span>
								<span class="text-xs text-muted-foreground">
									{t(`mcp.transport.${server.transport}`)}
								</span>
								{#if !server.enabled}
									<span class="text-xs text-muted-foreground">{t('mcp.disabled')}</span>
								{/if}
							</span>
							<span class="text-xs text-muted-foreground">
								{t('mcp.toolCount', { count: server.toolCount })}
							</span>
						</span>
					</label>
					{#if index >= 0}
						<McpToolRows
							serverId={server.id}
							bind:allowedTools={config.mcpServers[index].allowedTools}
							bind:overrides={config.tools.overrides}
							{approvals}
						/>
						<IssueList issues={issuesFor(errors, `mcpServers[${index}]`)} />
					{/if}
				</li>
			{/each}
		</ul>
		{#if missing > 0}
			<p class="text-sm text-destructive">{t('agents.mcp.missing', { count: missing })}</p>
		{/if}
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</div>
