<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { createQuery } from '@tanstack/svelte-query';
	import IssueList from './issue-list.svelte';
	import { issuesFor, type AgentConfig, type ConfigIssue } from '#lib/api/agents.ts';
	import {
		listOutputTypes,
		outputTypeQueryKeys,
		previewContract,
		type OutputType
	} from '#lib/api/output-types.ts';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Agent editor → Output (spec 05 §7, spec 14): the agent's output type, with the prompt section it adds.

	let {
		config = $bindable(),
		errors = [],
		warnings = []
	}: { config: AgentConfig; errors?: ConfigIssue[]; warnings?: ConfigIssue[] } = $props();

	const types = createQuery(() => ({
		queryKey: outputTypeQueryKeys.all,
		queryFn: listOutputTypes
	}));
	const selected = $derived(types.data?.find((o) => o.id === config.outputTypeId) ?? null);
	const builtIn = $derived((types.data ?? []).filter((o) => o.isBuiltIn));
	const custom = $derived((types.data ?? []).filter((o) => !o.isBuiltIn));

	const preview = createQuery(() => ({
		queryKey: ['output-types', selected?.id ?? '', 'preview', selected?.updatedAt ?? ''] as const,
		queryFn: () => previewContract(requestOf(selected!), selected!.id),
		enabled: !!selected
	}));

	function requestOf(type: OutputType) {
		return {
			name: type.name,
			kind: type.kind,
			description: type.description,
			contract: type.contract,
			jsonSchema: type.jsonSchema,
			skillId: type.skillId,
			validation: type.validation
		};
	}
</script>

<div class="flex flex-col gap-4" data-testid="section-output">
	<p class="text-sm text-muted-foreground">
		{t('agents.output.help')}
		<a href="/settings/output-types" class="underline">{t('agents.output.manage')}</a>
	</p>
	<IssueList issues={issuesFor(errors, 'outputTypeId')} />
	<IssueList issues={issuesFor(warnings, 'outputTypeId')} />
	{#if types.isError}
		<p role="alert" class="text-sm text-destructive">{types.error?.message}</p>
	{:else}
		<div class="flex max-w-md flex-col gap-1.5">
			<Label for="agent-output-type">{t('agents.output.type')}</Label>
			<select
				id="agent-output-type"
				class="h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
				value={config.outputTypeId ?? ''}
				onchange={(e) => (config.outputTypeId = e.currentTarget.value || null)}
			>
				<option value="">{t('agents.output.none')}</option>
				{#if custom.length}
					<optgroup label={t('agents.output.custom')}>
						{#each custom as type (type.id)}<option value={type.id}>{type.name}</option>{/each}
					</optgroup>
				{/if}
				<optgroup label={t('agents.output.builtIn')}>
					{#each builtIn as type (type.id)}<option value={type.id}>{type.name}</option>{/each}
				</optgroup>
			</select>
		</div>
		{#if selected}
			{#if selected.description}
				<p class="text-sm text-muted-foreground">{selected.description}</p>
			{/if}
			<div class="flex flex-col gap-1.5">
				<h3 class="text-sm font-medium">{t('agents.output.preview')}</h3>
				<pre
					{@attach scrollable}
					class="max-h-80 overflow-auto rounded-md border bg-muted/40 p-3 text-xs whitespace-pre-wrap"
					data-testid="agent-output-preview">{preview.data ?? ''}</pre>
			</div>
		{:else if config.outputTypeId && types.isSuccess}
			<p class="text-sm text-destructive">{t('agents.output.missing')}</p>
		{:else}
			<p class="text-sm text-muted-foreground">{t('agents.output.noneHelp')}</p>
		{/if}
	{/if}
</div>
