<script lang="ts">
	import { ArrowDown, ArrowUp, Plus, X } from '@lucide/svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import ModelPicker from '#lib/components/providers/model-picker.svelte';
	import NumberField from './number-field.svelte';
	import IssueList from './issue-list.svelte';
	import ModelHarnessNotice from './model-harness-notice.svelte';
	import {
		issuesFor,
		reasoningEfforts,
		type AgentConfig,
		type ConfigIssue
	} from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';
	import type { ModelRef } from '#lib/api/agents.ts';

	// Agent editor → Model. An external CLI agent doesn't work with these models (spec 08 §7): a notice says so, the
	// primary model becomes the side-task model, and the settings only otomo's own loop reads are collapsed.

	let {
		config = $bindable(),
		agentId,
		harnessAvailable = true,
		errors = [],
		warnings = []
	}: {
		config: AgentConfig;
		agentId: string;
		/** Whether the editor has the Harness section, so the notice can link to it. */
		harnessAvailable?: boolean;
		errors?: ConfigIssue[];
		warnings?: ConfigIssue[];
	} = $props();

	const external = $derived(config.harness.kind === 'ExternalCli');
	const cli = $derived(external ? config.harness.externalCli : null);
	const nativeOnlyErrors = $derived(
		errors.some((e) => e.field.startsWith('model.') && e.field !== 'model.primary')
	);
	// An error opens the collapsed settings; fixing it doesn't close them again.
	let nativeOnlyOpen = $state(false);
	$effect(() => {
		if (nativeOnlyErrors) nativeOnlyOpen = true;
	});

	let adding = $state(false);

	function move(index: number, by: -1 | 1) {
		const list = config.model.fallbacks;
		const [item] = list.splice(index, 1);
		list.splice(index + by, 0, item);
	}

	const messages = (field: string) => issuesFor(errors, field).map((i) => i.message);
</script>

{#snippet nativeOnly()}
	<fieldset class="flex flex-col gap-2">
		<legend class="text-sm font-medium">{t('agents.model.fallbacks')}</legend>
		<p class="text-xs text-muted-foreground">{t('agents.model.fallbacksHint')}</p>
		<ol class="flex flex-col gap-2">
			{#each config.model.fallbacks as fallback, index (`${fallback.connectionId}/${fallback.modelId}/${index}`)}
				<li class="flex flex-col gap-1">
					<div class="flex items-center gap-1">
						<span class="w-5 text-xs text-muted-foreground tabular-nums">{index + 1}.</span>
						<div class="min-w-0 flex-1">
							<ModelPicker
								value={fallback}
								onchange={(value: ModelRef) => (config.model.fallbacks[index] = value)}
							/>
						</div>
						<Button
							variant="ghost"
							size="icon"
							aria-label={t('agents.model.moveUp')}
							disabled={index === 0}
							onclick={() => move(index, -1)}
						>
							<ArrowUp />
						</Button>
						<Button
							variant="ghost"
							size="icon"
							aria-label={t('agents.model.moveDown')}
							disabled={index === config.model.fallbacks.length - 1}
							onclick={() => move(index, 1)}
						>
							<ArrowDown />
						</Button>
						<Button
							variant="ghost"
							size="icon"
							aria-label={t('agents.model.remove')}
							onclick={() => config.model.fallbacks.splice(index, 1)}
						>
							<X />
						</Button>
					</div>
					<IssueList issues={issuesFor(errors, `model.fallbacks[${index}]`)} />
					<IssueList issues={issuesFor(warnings, `model.fallbacks[${index}]`)} warning />
				</li>
			{/each}
		</ol>
		{#if adding}
			<ModelPicker
				value={null}
				onchange={(value: ModelRef) => {
					config.model.fallbacks.push(value);
					adding = false;
				}}
			/>
		{:else}
			<Button variant="outline" size="sm" class="self-start" onclick={() => (adding = true)}>
				<Plus />{t('agents.model.addFallback')}
			</Button>
		{/if}
	</fieldset>

	<div class="grid gap-4 sm:grid-cols-3">
		<div class="flex flex-col gap-1.5">
			<Label for="agent-reasoning">{t('agents.model.reasoning')}</Label>
			<select
				id="agent-reasoning"
				bind:value={config.model.reasoningEffort}
				class="h-9 rounded-md border border-input bg-surface px-3 text-sm shadow-xs"
			>
				{#each reasoningEfforts as effort (effort)}
					<option value={effort}>{t(`agents.model.reasoning.${effort}`)}</option>
				{/each}
			</select>
		</div>
		<NumberField
			id="agent-temperature"
			label={t('agents.model.temperature')}
			hint={t('agents.model.temperatureHint')}
			bind:value={config.model.temperature}
			nullable
			min={0}
			max={2}
			step={0.1}
			errors={messages('model.temperature')}
		/>
		<NumberField
			id="agent-max-output"
			label={t('agents.model.maxOutputTokens')}
			hint={t('agents.model.maxOutputTokensHint')}
			bind:value={config.model.maxOutputTokens}
			nullable
			min={1}
			errors={messages('model.maxOutputTokens')}
		/>
	</div>
{/snippet}

<div class="flex flex-col gap-6">
	{#if cli}
		<ModelHarnessNotice {cli} {agentId} {harnessAvailable} />
	{/if}
	<div class="flex flex-col gap-1.5">
		<Label for="agent-model">
			{external ? t('agents.model.sideTask') : t('agents.model.primary')}
		</Label>
		<div class="flex items-center gap-2">
			<div class="min-w-0 flex-1">
				<ModelPicker id="agent-model" bind:value={config.model.primary} />
			</div>
			{#if config.model.primary}
				<Button variant="ghost" size="sm" onclick={() => (config.model.primary = null)}>
					{t('agents.model.useDefault')}
				</Button>
			{/if}
		</div>
		{#if !config.model.primary}
			<p class="text-xs text-muted-foreground">{t('agents.model.default')}</p>
		{/if}
		<IssueList issues={issuesFor(errors, 'model.primary')} />
		<IssueList issues={issuesFor(warnings, 'model.primary')} warning />
		<IssueList issues={warnings.filter((w) => w.field === 'model')} warning />
	</div>

	{#if external}
		<details
			class="rounded-md border p-3"
			bind:open={nativeOnlyOpen}
			data-testid="model-native-only"
		>
			<summary class="cursor-pointer text-sm font-medium">{t('agents.model.nativeOnly')}</summary>
			<div class="mt-3 flex flex-col gap-6">{@render nativeOnly()}</div>
		</details>
	{:else}
		{@render nativeOnly()}
	{/if}
</div>
