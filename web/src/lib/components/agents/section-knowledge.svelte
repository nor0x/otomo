<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import IssueList from './issue-list.svelte';
	import NumberField from './number-field.svelte';
	import { issuesFor, type AgentConfig, type ConfigIssue } from '#lib/api/agents.ts';
	import { knowledgeQueryKeys, listKnowledgeBases } from '#lib/api/knowledge.ts';
	import StatusChip from '#lib/components/knowledge/status-chip.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Agent editor → Knowledge (spec 05 §7, spec 11): attached knowledge bases, auto-retrieval and write access.
	// knowledge_search is offered when a base is attached; knowledge_add only with "Allow writing" (and it is still
	// subject to approvals).

	let {
		config = $bindable(),
		errors = [],
		warnings = []
	}: { config: AgentConfig; errors?: ConfigIssue[]; warnings?: ConfigIssue[] } = $props();

	const bases = createQuery(() => ({
		queryKey: knowledgeQueryKeys.all,
		queryFn: listKnowledgeBases
	}));

	const known = $derived(new Set((bases.data ?? []).map((b) => b.id)));
	const missing = $derived(
		config.knowledge.knowledgeBaseIds.filter((id) => bases.isSuccess && !known.has(id))
	);

	function toggle(id: string, on: boolean) {
		const ids = config.knowledge.knowledgeBaseIds;
		config.knowledge.knowledgeBaseIds = on ? [...ids, id] : ids.filter((k) => k !== id);
	}
</script>

<div class="flex flex-col gap-4" data-testid="section-knowledge">
	<p class="text-sm text-muted-foreground">
		{t('agents.knowledge.help')}
		<a href="/knowledge" class="underline">{t('agents.knowledge.library')}</a>
	</p>
	<IssueList issues={issuesFor(errors, 'knowledge')} />
	<IssueList issues={issuesFor(warnings, 'knowledge')} />
	{#if bases.isError}
		<p role="alert" class="text-sm text-destructive">{bases.error?.message}</p>
	{:else if bases.data}
		{#if bases.data.length === 0}
			<p class="text-sm text-muted-foreground">{t('agents.knowledge.none')}</p>
		{:else}
			<ul class="flex flex-col divide-y rounded-md border">
				{#each bases.data as kb (kb.id)}
					<li>
						<label class="flex cursor-pointer items-start gap-3 p-3 hover:bg-muted/40">
							<input
								type="checkbox"
								class="mt-1 accent-primary"
								checked={config.knowledge.knowledgeBaseIds.includes(kb.id)}
								onchange={(e) => toggle(kb.id, e.currentTarget.checked)}
								aria-label={kb.name}
							/>
							<span class="flex min-w-0 flex-col gap-0.5">
								<span class="flex flex-wrap items-center gap-2">
									<span class="text-sm font-medium">{kb.name}</span>
									<StatusChip kind="base" status={kb.status} />
								</span>
								<span class="text-xs text-muted-foreground">
									{t('knowledge.documentCount', { count: String(kb.documentCount) })}
									{#if kb.description}· {kb.description}{/if}
								</span>
							</span>
						</label>
					</li>
				{/each}
			</ul>
		{/if}
		{#if missing.length > 0}
			<p class="text-sm text-destructive">
				{t('agents.knowledge.missing', { count: String(missing.length) })}
			</p>
		{/if}
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}

	<div class="flex flex-col gap-3 rounded-md border p-3">
		<label class="flex items-start gap-2 text-sm">
			<input
				type="checkbox"
				class="mt-0.5 accent-primary"
				bind:checked={config.knowledge.autoRetrieve}
			/>
			<span>
				<span class="font-medium">{t('agents.knowledge.autoRetrieve')}</span>
				<span class="block text-xs text-muted-foreground">
					{t('agents.knowledge.autoRetrieveHelp')}
				</span>
			</span>
		</label>
		{#if config.knowledge.autoRetrieve}
			<div class="w-40">
				<NumberField
					id="agent-knowledge-topk"
					label={t('agents.knowledge.topK')}
					bind:value={config.knowledge.autoRetrieveTopK}
					min={1}
					max={20}
				/>
			</div>
		{/if}
		<label class="flex items-start gap-2 text-sm">
			<input
				type="checkbox"
				class="mt-0.5 accent-primary"
				bind:checked={config.knowledge.allowWrite}
			/>
			<span>
				<span class="font-medium">{t('agents.knowledge.allowWrite')}</span>
				<span class="block text-xs text-muted-foreground">
					{t('agents.knowledge.allowWriteHelp')}
				</span>
			</span>
		</label>
	</div>
</div>
