<script lang="ts">
	import { formatNumber } from '#lib/i18n/format.ts';
	import { Plus, X } from '@lucide/svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import {
		issuesFor,
		renderInstructions,
		variableNames,
		type AgentConfig,
		type ConfigIssue
	} from '#lib/api/agents.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	const maxLength = 50_000;

	let {
		config = $bindable(),
		agentName,
		issues = []
	}: { config: AgentConfig; agentName: string; issues?: ConfigIssue[] } = $props();

	let tab = $state<'write' | 'preview'>('write');
	let textarea = $state<HTMLTextAreaElement | null>(null);

	// Variables are edited as rows so a renamed key keeps its place and value.
	let rows = $state<{ name: string; value: string }[]>([]);
	let lastSynced = '';
	$effect(() => {
		const incoming = JSON.stringify(config.variables);
		if (incoming !== lastSynced) {
			rows = Object.entries(config.variables).map(([name, value]) => ({ name, value }));
			lastSynced = incoming;
		}
	});

	function syncVariables() {
		const next: Record<string, string> = {};
		for (const row of rows) if (row.name.trim()) next[row.name.trim()] = row.value;
		lastSynced = JSON.stringify(next);
		config.variables = next;
	}

	function insert(name: string) {
		const token = `{{${name}}}`;
		const el = textarea;
		if (!el || tab !== 'write') {
			config.instructions += token;
			return;
		}
		const start = el.selectionStart;
		const end = el.selectionEnd;
		config.instructions =
			config.instructions.slice(0, start) + token + config.instructions.slice(end);
		requestAnimationFrame(() => {
			el.focus();
			el.setSelectionRange(start + token.length, start + token.length);
		});
	}

	const instructionIssues = $derived(issuesFor(issues, 'instructions'));
	const variableIssues = $derived(issuesFor(issues, 'variables'));
	const segment = 'rounded-md px-3 py-1 text-sm transition-colors';
</script>

<div class="flex flex-col gap-5">
	<div class="flex flex-col gap-2">
		<div class="flex items-center justify-between gap-2">
			<Label for="agent-instructions">{t('agents.instructions.label')}</Label>
			<div class="flex gap-1 rounded-md border p-0.5" role="tablist">
				{#each ['write', 'preview'] as const as option (option)}
					<button
						type="button"
						role="tab"
						aria-selected={tab === option}
						class={cn(
							segment,
							tab === option ? 'bg-accent text-accent-foreground' : 'hover:bg-muted'
						)}
						onclick={() => (tab = option)}
					>
						{t(`agents.instructions.${option}`)}
					</button>
				{/each}
			</div>
		</div>
		{#if tab === 'write'}
			<textarea
				id="agent-instructions"
				bind:this={textarea}
				bind:value={config.instructions}
				rows="16"
				spellcheck="true"
				aria-invalid={instructionIssues.length > 0 || undefined}
				class="min-h-64 w-full rounded-md border border-input bg-surface p-3 font-mono text-sm shadow-xs"
			></textarea>
		{:else}
			<div
				class="min-h-64 rounded-md border bg-muted/30 p-3 text-sm whitespace-pre-wrap"
				data-testid="instructions-preview"
			>
				{renderInstructions(config.instructions, config.variables, agentName)}
			</div>
			<p class="text-xs text-muted-foreground">{t('agents.instructions.previewHint')}</p>
		{/if}
		<div class="flex flex-wrap items-center justify-between gap-2">
			<div class="flex flex-wrap gap-1">
				{#each variableNames(config.variables) as name (name)}
					<button
						type="button"
						class="rounded-full border bg-muted px-2 py-0.5 font-mono text-xs hover:bg-accent"
						aria-label={t('agents.instructions.insert', { name })}
						onclick={() => insert(name)}
					>
						{`{{${name}}}`}
					</button>
				{/each}
			</div>
			<span class="text-xs text-muted-foreground tabular-nums">
				{t('agents.instructions.count', {
					count: formatNumber(config.instructions.length),
					max: formatNumber(maxLength)
				})}
			</span>
		</div>
		{#each instructionIssues as issue (issue.code)}
			<p class="text-xs text-destructive">{issue.message}</p>
		{/each}
	</div>

	<fieldset class="flex flex-col gap-2">
		<legend class="mb-2 text-sm font-medium">{t('agents.variables.title')}</legend>
		{#each rows as row, index (index)}
			<div class="flex gap-2">
				<Input
					aria-label={t('agents.variables.name')}
					placeholder={t('agents.variables.name')}
					class="font-mono"
					bind:value={row.name}
					oninput={syncVariables}
				/>
				<Input
					aria-label={t('agents.variables.value')}
					placeholder={t('agents.variables.value')}
					bind:value={row.value}
					oninput={syncVariables}
				/>
				<Button
					variant="ghost"
					size="icon"
					aria-label={t('agents.variables.remove', { name: row.name })}
					onclick={() => {
						rows.splice(index, 1);
						syncVariables();
					}}
				>
					<X />
				</Button>
			</div>
		{/each}
		<Button
			variant="outline"
			size="sm"
			class="self-start"
			onclick={() => rows.push({ name: '', value: '' })}
		>
			<Plus />{t('agents.variables.add')}
		</Button>
		{#each variableIssues as issue (issue.field)}
			<p class="text-xs text-destructive">{issue.message}</p>
		{/each}
	</fieldset>
</div>
