<script lang="ts">
	import { Lock } from '@lucide/svelte';
	import ApprovalSettings from './approval-settings.svelte';
	import IssueList from './issue-list.svelte';
	import {
		builtinTools,
		issuesFor,
		toggleTool,
		toolGroups,
		type AgentConfig,
		type ConfigIssue
	} from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';

	let {
		config = $bindable(),
		agentId,
		sandboxAvailable,
		approvals,
		errors = [],
		warnings = []
	}: {
		config: AgentConfig;
		agentId: string;
		/** The approval part shows when the server has approvals (spec 05 §9). */
		approvals: boolean;
		/** False when the sandbox section is hidden; sandbox tools can then only be switched off. */
		sandboxAvailable: boolean;
		errors?: ConfigIssue[];
		warnings?: ConfigIssue[];
	} = $props();
</script>

<div class="flex flex-col gap-5">
	<h3 class="text-sm font-medium">{t('agents.tools.builtins')}</h3>
	{#each toolGroups as group (group)}
		<fieldset class="flex flex-col gap-1">
			<legend class="mb-1 text-xs font-medium tracking-wide text-muted-foreground uppercase">
				{t(`agents.tools.group.${group}`)}
			</legend>
			{#each builtinTools.filter((tool) => tool.group === group) as tool (tool.name)}
				{@const enabled = tool.locked || config.tools.enabledBuiltins.includes(tool.name)}
				{@const blocked =
					tool.needsSandbox && !config.sandbox.enabled && !sandboxAvailable && !enabled}
				<label class="flex items-start gap-3 rounded-md px-2 py-1.5 hover:bg-muted/40">
					<input
						type="checkbox"
						class="mt-0.5 accent-primary"
						checked={enabled}
						disabled={tool.locked || blocked}
						data-tool={tool.name}
						onchange={(e) =>
							(config.tools.enabledBuiltins = toggleTool(
								config.tools.enabledBuiltins,
								tool.name,
								e.currentTarget.checked
							))}
					/>
					<span class="flex flex-col">
						<span class="font-mono text-sm">{tool.name}</span>
						<span class="text-xs text-muted-foreground">{t(`agents.tools.${tool.name}`)}</span>
					</span>
					{#if tool.locked}
						<span class="ml-auto flex items-center gap-1 text-xs text-muted-foreground">
							<Lock class="size-3" />{t('agents.tools.locked')}
						</span>
					{:else if tool.needsSandbox}
						<span class="ml-auto text-xs text-muted-foreground">
							{t('agents.tools.needsSandbox')}
						</span>
					{/if}
				</label>
				<IssueList
					issues={issuesFor(
						errors,
						`tools.enabledBuiltins[${config.tools.enabledBuiltins.indexOf(tool.name)}]`
					)}
				/>
			{/each}
		</fieldset>
	{/each}
	<IssueList
		issues={errors.filter(
			(e) =>
				e.field === 'tools' || e.field === 'tools.enabledBuiltins' || e.field === 'sandbox.enabled'
		)}
	/>
	<IssueList issues={issuesFor(warnings, 'tools')} warning />
	{#if approvals}
		<ApprovalSettings bind:config {agentId} {errors} />
	{/if}
</div>
