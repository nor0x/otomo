<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import IssueList from './issue-list.svelte';
	import { issuesFor, type AgentConfig, type ConfigIssue } from '#lib/api/agents.ts';
	import { listSkills, skillQueryKeys } from '#lib/api/skills.ts';
	import SourceBadge from '#lib/components/skills/source-badge.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Agent editor → Skills (spec 05 §7, spec 12 §7): pick skills from the library. Only their names and descriptions
	// go into the prompt; the agent loads a skill with load_skill when a task matches it.

	let {
		config = $bindable(),
		errors = [],
		warnings = []
	}: { config: AgentConfig; errors?: ConfigIssue[]; warnings?: ConfigIssue[] } = $props();

	const skills = createQuery(() => ({ queryKey: skillQueryKeys.all, queryFn: listSkills }));

	const known = $derived(new Set((skills.data ?? []).map((s) => s.id)));
	const missing = $derived(config.skillIds.filter((id) => skills.isSuccess && !known.has(id)));

	function toggle(id: string, on: boolean) {
		config.skillIds = on ? [...config.skillIds, id] : config.skillIds.filter((s) => s !== id);
	}
</script>

<div class="flex flex-col gap-4" data-testid="section-skills">
	<p class="text-sm text-muted-foreground">
		{t('agents.skills.help')}
		<a href="/skills" class="underline">{t('agents.skills.library')}</a>
	</p>
	<IssueList issues={issuesFor(errors, 'skillIds')} />
	<IssueList issues={issuesFor(warnings, 'skillIds')} />
	{#if skills.isError}
		<p role="alert" class="text-sm text-destructive">{skills.error?.message}</p>
	{:else if skills.data}
		{#if skills.data.length === 0}
			<p class="text-sm text-muted-foreground">{t('agents.skills.none')}</p>
		{/if}
		<ul class="flex flex-col divide-y rounded-md border">
			{#each skills.data as skill (skill.id)}
				<li>
					<label class="flex cursor-pointer items-start gap-3 p-3 hover:bg-muted/40">
						<input
							type="checkbox"
							class="mt-1 accent-primary"
							checked={config.skillIds.includes(skill.id)}
							onchange={(e) => toggle(skill.id, e.currentTarget.checked)}
							aria-label={skill.name}
						/>
						<span class="flex min-w-0 flex-col gap-0.5">
							<span class="flex flex-wrap items-center gap-2">
								<span class="font-mono text-sm font-medium">{skill.name}</span>
								<SourceBadge source={skill.source} />
								{#if !skill.enabled}
									<span class="text-xs text-muted-foreground">{t('agents.skills.disabled')}</span>
								{/if}
							</span>
							<span class="text-sm text-muted-foreground">{skill.description}</span>
						</span>
					</label>
				</li>
			{/each}
		</ul>
		{#if missing.length > 0}
			<p class="text-sm text-destructive">
				{t('agents.skills.missing', { count: String(missing.length) })}
			</p>
		{/if}
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</div>
