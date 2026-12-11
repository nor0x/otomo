<script lang="ts">
	import NumberField from './number-field.svelte';
	import { issuesFor, type AgentConfig, type ConfigIssue } from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';

	let { config = $bindable(), errors = [] }: { config: AgentConfig; errors?: ConfigIssue[] } =
		$props();

	const messages = (field: string) => issuesFor(errors, field).map((i) => i.message);
</script>

<div class="flex flex-col gap-6">
	<fieldset class="grid gap-4 sm:grid-cols-3">
		<legend class="mb-3 text-sm font-medium">{t('agents.limits.limits')}</legend>
		<NumberField
			id="agent-max-steps"
			label={t('agents.limits.maxSteps')}
			bind:value={config.limits.maxSteps}
			min={1}
			max={1000}
			errors={messages('limits.maxSteps')}
		/>
		<NumberField
			id="agent-max-duration"
			label={t('agents.limits.maxDuration')}
			bind:value={config.limits.maxDurationMinutes}
			min={1}
			max={10080}
			errors={messages('limits.maxDurationMinutes')}
		/>
		<NumberField
			id="agent-max-cost"
			label={t('agents.limits.maxCost')}
			hint={t('agents.limits.maxCostHint')}
			bind:value={config.limits.maxCostUsd}
			nullable
			min={0}
			step="any"
			errors={messages('limits.maxCostUsd')}
		/>
	</fieldset>
	<fieldset class="grid gap-4 sm:grid-cols-3">
		<legend class="mb-3 text-sm font-medium">{t('agents.limits.context')}</legend>
		<NumberField
			id="agent-compact-at"
			label={t('agents.limits.compactAt')}
			bind:value={config.context.compactAtPercent}
			min={10}
			max={95}
			errors={messages('context.compactAtPercent')}
		/>
		<NumberField
			id="agent-keep-recent"
			label={t('agents.limits.keepRecent')}
			bind:value={config.context.keepRecentTurns}
			min={0}
			max={100}
			errors={messages('context.keepRecentTurns')}
		/>
		<NumberField
			id="agent-max-tool-result"
			label={t('agents.limits.maxToolResult')}
			bind:value={config.context.maxToolResultChars}
			min={1000}
			max={1000000}
			errors={messages('context.maxToolResultChars')}
		/>
	</fieldset>
</div>
