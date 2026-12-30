<script lang="ts">
	import { SquareTerminal } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import IssueList from './issue-list.svelte';
	import NumberField from './number-field.svelte';
	import SecretEnvEditor from './secret-env-editor.svelte';
	import {
		issuesFor,
		withSandboxTools,
		type AgentConfig,
		type ConfigIssue
	} from '#lib/api/agents.ts';
	import { listSandboxTemplates, queryKeys, sandboxOfAgent } from '#lib/api/sandboxes.ts';
	import ResetProfileButton from '#lib/components/browser/reset-profile-button.svelte';
	import SandboxPanel from '#lib/components/sandbox/sandbox-panel.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Agent editor → Sandbox & browser (spec 05 §7 item 10, spec 09 §7, spec 10 §7–8): the sandbox switch, template,
	// resources and idle suspend, the browser mode (it runs in the sandbox), plus the sandbox's status and actions once
	// it exists.

	let {
		config = $bindable(),
		agentId,
		savedEnabled,
		errors = [],
		warnings = []
	}: {
		config: AgentConfig;
		agentId: string;
		/** Whether the saved version has the sandbox on (the row exists only then). */
		savedEnabled: boolean;
		errors?: ConfigIssue[];
		warnings?: ConfigIssue[];
	} = $props();

	const templates = createQuery(() => ({
		queryKey: queryKeys.templates,
		queryFn: listSandboxTemplates
	}));
	const sandbox = createQuery(() => ({
		queryKey: queryKeys.sandboxes(agentId),
		queryFn: () => sandboxOfAgent(agentId),
		enabled: savedEnabled
	}));

	const templateSecretNames = $derived(
		(templates.data ?? [])
			.find((x) => x.id === config.sandbox.templateId)
			?.secretEnvVars.map((v) => v.name) ?? []
	);
	const messages = (field: string) => issuesFor(errors, field).map((i) => i.message);
	const browserModes = ['Off', 'Headless', 'Headful'] as const;
	const browserMode = $derived(config.browser?.mode ?? 'Off');

	// Turning the sandbox on also switches on the shell and file tools, or the agent gets a container it cannot use
	// (spec 06 §5.4). Turning it off leaves them; the validator reports them until the user removes them.
	function setSandbox(on: boolean) {
		config.sandbox.enabled = on;
		if (on) config.tools.enabledBuiltins = withSandboxTools(config.tools.enabledBuiltins);
	}

	function setBrowserMode(mode: (typeof browserModes)[number]) {
		config.browser = { ...config.browser, mode };
	}
</script>

<div class="flex flex-col gap-6" data-testid="section-sandbox">
	<label class="flex items-start gap-3">
		<input
			type="checkbox"
			class="mt-1 accent-primary"
			checked={config.sandbox.enabled}
			onchange={(e) => setSandbox(e.currentTarget.checked)}
			data-testid="sandbox-enabled"
		/>
		<span class="flex flex-col">
			<span class="text-sm font-medium">{t('agents.sandbox.enabled')}</span>
			<span class="text-xs text-muted-foreground">{t('agents.sandbox.enabledHelp')}</span>
		</span>
	</label>
	<IssueList issues={issuesFor(errors, 'sandbox.enabled')} />

	{#if config.sandbox.enabled}
		<div class="flex flex-col gap-1.5">
			<Label for="agent-sandbox-template">{t('agents.sandbox.template')}</Label>
			<select
				id="agent-sandbox-template"
				class="h-9 rounded-md border border-input bg-surface px-3 text-sm shadow-xs"
				value={config.sandbox.templateId ?? ''}
				onchange={(e) => (config.sandbox.templateId = e.currentTarget.value || null)}
			>
				<option value="">{t('agents.sandbox.defaultTemplate')}</option>
				{#each templates.data ?? [] as template (template.id)}
					<option value={template.id}>{template.name}</option>
				{/each}
			</select>
			<p class="text-xs text-muted-foreground">
				{t('agents.sandbox.templateHelp')}
				<a href="/settings/sandbox-templates" class="underline">{t('settings.sandboxTemplates')}</a>
			</p>
			<IssueList issues={issuesFor(errors, 'sandbox.templateId')} />
		</div>

		<SecretEnvEditor
			bind:secretEnv={() => config.sandbox.secretEnv ?? {}, (v) => (config.sandbox.secretEnv = v)}
			templateNames={templateSecretNames}
			{errors}
		/>

		<fieldset class="grid gap-4 sm:grid-cols-2 lg:grid-cols-4">
			<legend class="mb-3 text-sm font-medium">{t('agents.sandbox.resources')}</legend>
			<NumberField
				id="agent-sandbox-cpu"
				label={t('agents.sandbox.cpu')}
				bind:value={config.sandbox.resources.cpuLimit}
				min={0.25}
				max={64}
				step="any"
				errors={messages('sandbox.resources.cpuLimit')}
			/>
			<NumberField
				id="agent-sandbox-memory"
				label={t('agents.sandbox.memory')}
				bind:value={config.sandbox.resources.memoryMb}
				min={256}
				max={262144}
				errors={messages('sandbox.resources.memoryMb')}
			/>
			<NumberField
				id="agent-sandbox-pids"
				label={t('agents.sandbox.pids')}
				bind:value={config.sandbox.resources.pidsLimit}
				min={64}
				max={65536}
				errors={messages('sandbox.resources.pidsLimit')}
			/>
			<NumberField
				id="agent-sandbox-idle"
				label={t('agents.sandbox.idle')}
				hint={t('agents.sandbox.idleHelp')}
				bind:value={config.sandbox.idleSuspendMinutes}
				min={1}
				max={10080}
				errors={messages('sandbox.idleSuspendMinutes')}
			/>
		</fieldset>
		<p class="text-xs text-muted-foreground">{t('agents.sandbox.resourcesHelp')}</p>

		<fieldset class="flex flex-col gap-2" data-testid="browser-mode">
			<legend class="mb-1 text-sm font-medium">{t('agents.browser.mode')}</legend>
			{#each browserModes as mode (mode)}
				<label class="flex items-start gap-3">
					<input
						type="radio"
						name="agent-browser-mode"
						class="mt-1 accent-primary"
						value={mode}
						checked={browserMode === mode}
						onchange={() => setBrowserMode(mode)}
					/>
					<span class="flex flex-col">
						<span class="text-sm">{t(`agents.browser.${mode}`)}</span>
						<span class="text-xs text-muted-foreground">{t(`agents.browser.${mode}Help`)}</span>
					</span>
				</label>
			{/each}
			<IssueList issues={issuesFor(errors, 'browser')} />
			<div data-testid="browser-warnings">
				<IssueList issues={issuesFor(warnings, 'browser')} warning />
			</div>
			{#if savedEnabled && sandbox.data}
				<div class="flex flex-wrap items-center gap-3 pt-1">
					<ResetProfileButton sandboxId={sandbox.data.id} />
					<span class="text-xs text-muted-foreground">{t('browser.reset.help')}</span>
				</div>
			{/if}
		</fieldset>
	{:else}
		<p class="text-xs text-muted-foreground" data-testid="secret-env-off">
			{t('agents.secretEnv.sandboxOff')}
		</p>
	{/if}
	<IssueList issues={issuesFor(warnings, 'sandbox')} warning />

	{#if savedEnabled && sandbox.data}
		<section class="flex flex-col gap-3 border-t pt-4">
			<div class="flex items-center justify-between gap-2">
				<h3 class="text-sm font-medium">{t('agents.sandbox.status')}</h3>
				<Button size="sm" variant="outline" href="/agents/{agentId}/computer/terminal">
					<SquareTerminal />{t('chat.header.terminal')}
				</Button>
			</div>
			<SandboxPanel sandboxId={sandbox.data.id} />
		</section>
	{/if}
</div>
