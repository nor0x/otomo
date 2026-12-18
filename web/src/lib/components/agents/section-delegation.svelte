<script lang="ts">
	import { ShieldAlert } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import IssueList from './issue-list.svelte';
	import NumberField from './number-field.svelte';
	import {
		issuesFor,
		listAgents,
		queryKeys,
		type AgentConfig,
		type ConfigIssue
	} from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';

	// Agent editor → Delegation & workspace control (spec 05 §7, spec 17 §5, spec 23 §6.7): whether it knows its
	// colleagues (a system-prompt section, on by default), delegation on/off, which agents it may
	// delegate to (none ticked = any; exec_in_agent_sandbox only works on ticked agents), the depth limit, and workspace
	// control (always approval-gated). Both are off by default.

	let {
		config = $bindable(),
		agentId,
		errors = [],
		warnings = []
	}: {
		config: AgentConfig;
		agentId: string;
		errors?: ConfigIssue[];
		warnings?: ConfigIssue[];
	} = $props();

	const agents = createQuery(() => ({
		queryKey: queryKeys.agents(false),
		queryFn: () => listAgents(false)
	}));
	const others = $derived((agents.data ?? []).filter((a) => a.id !== agentId));

	const messages = (field: string) => issuesFor(errors, field).map((i) => i.message);

	function toggle(id: string, on: boolean) {
		const ids = config.delegation.allowedAgentIds.filter((x) => x !== id);
		config.delegation.allowedAgentIds = on ? [...ids, id] : ids;
	}
</script>

<div class="flex flex-col gap-6" data-testid="section-delegation">
	<label class="flex items-start gap-3 border-b pb-6">
		<input
			type="checkbox"
			class="mt-1 accent-primary"
			checked={config.colleagues?.enabled ?? true}
			onchange={(e) => (config.colleagues = { enabled: e.currentTarget.checked })}
			data-testid="colleagues-enabled"
		/>
		<span class="flex flex-col">
			<span class="text-sm font-medium">{t('agents.colleagues.enabled')}</span>
			<span class="text-xs text-muted-foreground">{t('agents.colleagues.help')}</span>
		</span>
	</label>

	<label class="flex items-start gap-3">
		<input
			type="checkbox"
			class="mt-1 accent-primary"
			bind:checked={config.delegation.enabled}
			data-testid="delegation-enabled"
		/>
		<span class="flex flex-col">
			<span class="text-sm font-medium">{t('agents.delegation.enabled')}</span>
			<span class="text-xs text-muted-foreground">{t('agents.delegation.enabledHelp')}</span>
		</span>
	</label>
	<IssueList issues={issuesFor(errors, 'delegation.enabled')} />

	{#if config.delegation.enabled}
		<fieldset class="flex flex-col gap-2">
			<legend class="mb-1 text-sm font-medium">{t('agents.delegation.allowed')}</legend>
			<p class="text-xs text-muted-foreground">{t('agents.delegation.allowedHelp')}</p>
			{#if !others.length}
				<p class="text-sm text-muted-foreground">{t('agents.delegation.noOthers')}</p>
			{:else}
				<ul class="flex flex-col gap-1 rounded-md border p-2" data-testid="delegation-agents">
					{#each others as agent (agent.id)}
						<li>
							<label class="flex items-center gap-2 rounded px-1 py-1 text-sm hover:bg-muted/50">
								<input
									type="checkbox"
									class="accent-primary"
									checked={config.delegation.allowedAgentIds.includes(agent.id)}
									onchange={(e) => toggle(agent.id, e.currentTarget.checked)}
								/>
								<span class="min-w-0 flex-1 truncate">{agent.name}</span>
								<span class="shrink-0 text-xs text-muted-foreground">@{agent.slug}</span>
							</label>
						</li>
					{/each}
				</ul>
			{/if}
			<p class="text-xs text-muted-foreground" data-testid="delegation-scope">
				{config.delegation.allowedAgentIds.length
					? t('agents.delegation.someAllowed', {
							count: config.delegation.allowedAgentIds.length
						})
					: t('agents.delegation.anyAllowed')}
			</p>
			<IssueList issues={issuesFor(errors, 'delegation.allowedAgentIds')} />
		</fieldset>
		<div class="max-w-48">
			<NumberField
				id="agent-delegation-depth"
				label={t('agents.delegation.maxDepth')}
				hint={t('agents.delegation.maxDepthHint')}
				bind:value={config.delegation.maxDepth}
				min={1}
				max={5}
				errors={messages('delegation.maxDepth')}
			/>
		</div>
	{/if}

	<label class="flex items-start gap-3 border-t pt-6">
		<input
			type="checkbox"
			class="mt-1 accent-primary"
			bind:checked={config.workspaceControl.enabled}
			data-testid="workspace-control-enabled"
		/>
		<span class="flex flex-col">
			<span class="text-sm font-medium">{t('agents.workspaceControl.enabled')}</span>
			<span class="text-xs text-muted-foreground">{t('agents.workspaceControl.help')}</span>
		</span>
	</label>
	{#if config.workspaceControl.enabled}
		<p
			class="flex items-start gap-2 rounded-md border border-status-waiting/40 bg-status-waiting/5 p-3 text-xs"
		>
			<ShieldAlert class="mt-0.5 size-4 shrink-0 text-status-waiting" />
			{t('agents.workspaceControl.warning')}
		</p>
	{/if}
	<IssueList
		issues={[...issuesFor(warnings, 'delegation'), ...issuesFor(warnings, 'workspaceControl')]}
		warning
	/>
</div>
