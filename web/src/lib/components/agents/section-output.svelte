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
	import { formatNumber } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import { defaultUiSettings, getOpenUiLibrary, openUiQueryKeys } from '#lib/api/openui.ts';
	import NumberField from './number-field.svelte';

	// Agent editor → Output (spec 05 §7, spec 14): the agent's output type, with the prompt section it adds; and
	// interactive UI in chat (spec 27 §6.7) with the size of the section it adds.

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

	const library = createQuery(() => ({
		queryKey: openUiQueryKeys.library,
		queryFn: getOpenUiLibrary,
		staleTime: Infinity
	}));
	const ui = $derived({ ...defaultUiSettings, ...config.ui });
	const messages = (field: string) => issuesFor(errors, field).map((i) => i.message);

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

	<div class="flex flex-col gap-3 border-t pt-4">
		<label class="flex items-start gap-3">
			<input
				type="checkbox"
				class="mt-1 accent-primary"
				checked={ui.inline}
				onchange={(e) => (config.ui = { ...ui, inline: e.currentTarget.checked })}
				data-testid="ui-inline"
			/>
			<span class="flex flex-col">
				<span class="text-sm font-medium">{t('agents.ui.inline')}</span>
				<span class="text-xs text-muted-foreground">{t('agents.ui.inlineHelp')}</span>
				{#if library.data}
					<span class="text-xs text-muted-foreground" data-testid="ui-inline-tokens">
						{t('agents.ui.tokens', { tokens: formatNumber(library.data.promptTokens) })}
					</span>
				{/if}
			</span>
		</label>
		<IssueList issues={issuesFor(errors, 'ui.inline')} />
		{#if ui.inline}
			<details class="text-sm" data-testid="ui-advanced">
				<summary class="cursor-pointer text-muted-foreground">{t('agents.ui.advanced')}</summary>
				<div class="mt-3 max-w-xs">
					<NumberField
						id="agent-ui-max-repairs"
						label={t('agents.ui.maxRepairs')}
						hint={t('agents.ui.maxRepairsHelp')}
						bind:value={() => ui.maxRepairs, (value) => (config.ui = { ...ui, maxRepairs: value })}
						min={0}
						max={3}
						errors={messages('ui.maxRepairs')}
					/>
				</div>
			</details>
		{/if}
	</div>
</div>
