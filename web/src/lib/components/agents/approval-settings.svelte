<script lang="ts">
	import { FlaskConical, Plus, X } from '@lucide/svelte';
	import IssueList from './issue-list.svelte';
	import NumberField from './number-field.svelte';
	import {
		approvalModes,
		builtinTools,
		issuesFor,
		testApproval,
		type AgentConfig,
		type ApprovalTestResult,
		type ConfigIssue,
		type ToolApprovalOverride
	} from '#lib/api/agents.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The approval part of Tools & approvals (spec 05 §7, spec 15 §7): mode, allow and block lists, per-tool
	// overrides, the timeout, and a tester that runs the gate on the unsaved config.

	let {
		config = $bindable(),
		agentId,
		errors = []
	}: { config: AgentConfig; agentId: string; errors?: ConfigIssue[] } = $props();

	const overrides: ToolApprovalOverride[] = ['Inherit', 'AlwaysAsk', 'NeverAsk'];
	const examples = [
		'shell(npm test)',
		'shell(git *)',
		'write_file(docs/*)',
		'web_fetch(*.wikipedia.org)',
		'mcp__linear__*'
	];

	let testTool = $state('shell');
	let testCommand = $state('git status && rm -rf build');
	let testArgs = $state('{}');
	let testing = $state(false);
	let result = $state<ApprovalTestResult | null>(null);
	let testError = $state<string | null>(null);

	function setOverride(tool: string, value: ToolApprovalOverride) {
		const next = { ...config.tools.overrides };
		if (value === 'Inherit') delete next[tool];
		else next[tool] = value;
		config.tools.overrides = next;
	}

	async function runTest() {
		testError = null;
		result = null;
		let args: unknown;
		if (testTool === 'shell') {
			args = { command: testCommand };
		} else {
			try {
				args = JSON.parse(testArgs || '{}');
			} catch {
				testError = t('agents.approvals.test.badJson');
				return;
			}
		}
		testing = true;
		try {
			result = await testApproval(agentId, {
				tool: testTool.trim(),
				arguments: args,
				config: $state.snapshot(config)
			});
		} catch (error) {
			testError = error instanceof ApiError ? (error.detail ?? error.title) : String(error);
		} finally {
			testing = false;
		}
	}

	const decisions = ['Allow', 'Ask', 'Auto', 'Deny'] as const;
	function decisionLabel(decision: string): string {
		const known = decisions.find((d) => d === decision);
		return known ? t(`agents.approvals.decision.${known}`) : decision;
	}

	const decisionClass: Record<string, string> = {
		Allow: 'bg-status-running/15 text-status-running',
		Ask: 'bg-status-waiting/15 text-status-waiting',
		Auto: 'bg-primary/15 text-primary',
		Deny: 'bg-destructive/15 text-destructive'
	};
</script>

{#snippet patternList(kind: 'allow' | 'block')}
	{@const list = config.approval[kind]}
	<fieldset class="flex flex-col gap-2" data-testid={`approval-${kind}`}>
		<legend class="mb-1 text-sm font-medium">{t(`agents.approvals.${kind}`)}</legend>
		<p class="text-xs text-muted-foreground">{t(`agents.approvals.${kind}Help`)}</p>
		{#each list, i (i)}
			<div class="flex items-center gap-2">
				<Input
					class="flex-1 font-mono"
					aria-label={t(`agents.approvals.${kind}Pattern`, { n: i + 1 })}
					bind:value={config.approval[kind][i]}
					aria-invalid={issuesFor(errors, `approval.${kind}[${i}]`).length > 0 || undefined}
				/>
				<button
					type="button"
					class="rounded-md p-1.5 text-muted-foreground hover:bg-muted"
					aria-label={t('agents.approvals.remove')}
					onclick={() => (config.approval[kind] = list.filter((__, j) => j !== i))}
				>
					<X class="size-4" />
				</button>
			</div>
			<IssueList issues={issuesFor(errors, `approval.${kind}[${i}]`)} />
		{/each}
		<Button
			variant="outline"
			size="sm"
			class="self-start"
			onclick={() => (config.approval[kind] = [...list, ''])}
		>
			<Plus />{t(`agents.approvals.add.${kind}`)}
		</Button>
	</fieldset>
{/snippet}

<section class="flex flex-col gap-5 border-t pt-5" data-testid="approval-settings">
	<h3 class="text-sm font-medium">{t('agents.approvals.title')}</h3>

	<fieldset class="flex flex-col gap-2">
		<legend class="mb-1 text-sm font-medium">{t('agents.approvals.mode')}</legend>
		{#each approvalModes as mode (mode)}
			<label class="flex items-start gap-3 rounded-md px-2 py-1.5 hover:bg-muted/40">
				<input
					type="radio"
					name="approval-mode"
					class="mt-1 accent-primary"
					value={mode}
					bind:group={config.approval.mode}
				/>
				<span class="flex flex-col">
					<span class="text-sm">{t(`agents.approvals.mode.${mode}`)}</span>
					<span class="text-xs text-muted-foreground">
						{t(`agents.approvals.mode.${mode}Help`)}
					</span>
				</span>
			</label>
		{/each}
		<p class="text-xs text-muted-foreground">{t('agents.approvals.alwaysApply')}</p>
	</fieldset>

	{@render patternList('allow')}
	{@render patternList('block')}

	<details class="rounded-md border p-3 text-sm">
		<summary class="cursor-pointer font-medium">{t('agents.approvals.syntax')}</summary>
		<div class="mt-2 flex flex-col gap-2 text-xs text-muted-foreground">
			<p>{t('agents.approvals.syntax.body')}</p>
			<p>{t('agents.approvals.syntax.shell')}</p>
			<ul class="flex flex-wrap gap-1.5">
				{#each examples as example (example)}
					<li><code class="rounded bg-muted px-1.5 py-0.5 font-mono">{example}</code></li>
				{/each}
			</ul>
		</div>
	</details>

	<NumberField
		id="approval-timeout"
		label={t('agents.approvals.timeout')}
		hint={t('agents.approvals.timeoutHint')}
		bind:value={config.approval.timeoutMinutes}
		min={0}
		max={10080}
		errors={issuesFor(errors, 'approval.timeoutMinutes').map((i) => i.message)}
	/>

	<fieldset class="flex flex-col gap-1">
		<legend class="mb-1 text-sm font-medium">{t('agents.approvals.overrides')}</legend>
		<p class="mb-1 text-xs text-muted-foreground">{t('agents.approvals.overridesHelp')}</p>
		{#each builtinTools.filter((tool) => tool.name !== 'ask_user') as tool (tool.name)}
			<div class="flex items-center gap-3 px-2 py-1">
				<label for={`override-${tool.name}`} class="flex-1 font-mono text-sm">{tool.name}</label>
				<select
					id={`override-${tool.name}`}
					class="h-8 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
					value={config.tools.overrides[tool.name] ?? 'Inherit'}
					onchange={(e) => setOverride(tool.name, e.currentTarget.value as ToolApprovalOverride)}
				>
					{#each overrides as value (value)}
						<option {value}>{t(`agents.approvals.override.${value}`)}</option>
					{/each}
				</select>
			</div>
		{/each}
	</fieldset>

	<div class="flex flex-col gap-3 rounded-md border bg-muted/20 p-3" data-testid="approval-tester">
		<h4 class="flex items-center gap-2 text-sm font-medium">
			<FlaskConical class="size-4" />{t('agents.approvals.test.title')}
		</h4>
		<p class="text-xs text-muted-foreground">{t('agents.approvals.test.body')}</p>
		<div class="grid gap-3 sm:grid-cols-[12rem_1fr]">
			<div class="flex flex-col gap-1.5">
				<Label for="approval-test-tool">{t('agents.approvals.test.tool')}</Label>
				<Input id="approval-test-tool" list="approval-test-tools" bind:value={testTool} />
				<datalist id="approval-test-tools">
					{#each builtinTools as tool (tool.name)}<option value={tool.name}></option>{/each}
				</datalist>
			</div>
			{#if testTool === 'shell'}
				<div class="flex flex-col gap-1.5">
					<Label for="approval-test-command">{t('agents.approvals.test.command')}</Label>
					<Input id="approval-test-command" class="font-mono" bind:value={testCommand} />
				</div>
			{:else}
				<div class="flex flex-col gap-1.5">
					<Label for="approval-test-args">{t('agents.approvals.test.arguments')}</Label>
					<Input
						id="approval-test-args"
						class="font-mono"
						bind:value={testArgs}
						placeholder={'{"path": "docs/readme.md"}'}
					/>
				</div>
			{/if}
		</div>
		<Button
			size="sm"
			variant="outline"
			class="self-start"
			disabled={testing || !testTool.trim()}
			onclick={runTest}
		>
			{t('agents.approvals.test.run')}
		</Button>
		{#if testError}<p role="alert" class="text-xs text-destructive">{testError}</p>{/if}
		{#if result}
			<div
				class="flex flex-col gap-1 text-sm"
				data-testid="approval-test-result"
				aria-live="polite"
			>
				<div class="flex items-center gap-2">
					<span
						class={cn(
							'rounded-full px-2 py-0.5 text-xs font-medium',
							decisionClass[result.decision]
						)}
						data-testid="approval-decision"
					>
						{decisionLabel(result.decision)}
					</span>
					<span>{result.reason}</span>
				</div>
				{#if result.rule}
					<p class="text-xs text-muted-foreground">
						{t('agents.approvals.test.rule')}
						<code class="font-mono" data-testid="approval-rule">{result.rule}</code>
					</p>
				{/if}
				{#if result.approvalKey}
					<p class="text-xs text-muted-foreground">
						{t('agents.approvals.test.key')} <code class="font-mono">{result.approvalKey}</code>
					</p>
				{/if}
				{#if !result.toolKnown}
					<p class="text-xs text-muted-foreground">{t('agents.approvals.test.unknownTool')}</p>
				{/if}
			</div>
		{/if}
	</div>
</section>
