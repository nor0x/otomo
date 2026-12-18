<script lang="ts">
	import { Plus, Search, Sparkles, Upload } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { goto } from '$app/navigation';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import EmptyState from '#lib/components/common/empty-state.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import ImportSkillDialog from '#lib/components/skills/import-skill-dialog.svelte';
	import NewSkillDialog from '#lib/components/skills/new-skill-dialog.svelte';
	import SourceBadge from '#lib/components/skills/source-badge.svelte';
	import { listSkills, skillQueryKeys, type SkillWithEtag } from '#lib/api/skills.ts';
	import { listAgents, queryKeys as agentQueryKeys } from '#lib/api/agents.ts';
	import AvatarStack from '#lib/components/library/avatar-stack.svelte';
	import { giveToAgent } from '#lib/components/library/give-to-agent.svelte.ts';
	import { usersOf } from '#lib/components/library/uses.ts';
	import { toast } from 'svelte-sonner';
	import { t } from '#lib/i18n/t.ts';

	// The skill library (spec 12 §7): search, source badge, used-by count; import and new skill. A Library page
	// (spec 23 §7.7): the faces of the agents using each skill, and a new skill can be given to an agent right away.

	const agents = createQuery(() => ({
		queryKey: agentQueryKeys.agents(false),
		queryFn: () => listAgents()
	}));

	const queryClient = useQueryClient();
	const skills = createQuery(() => ({ queryKey: skillQueryKeys.all, queryFn: listSkills }));

	let search = $state('');
	let importOpen = $state(false);
	let newOpen = $state(false);

	const filtered = $derived.by(() => {
		const q = search.trim().toLowerCase();
		const list = skills.data ?? [];
		return q
			? list.filter((s) => s.name.includes(q) || s.description.toLowerCase().includes(q))
			: list;
	});

	async function opened(result: SkillWithEtag) {
		await queryClient.invalidateQueries({ queryKey: skillQueryKeys.all });
		await goto(`/skills/${result.skill.id}`);
		const gift = { kind: 'skill' as const, id: result.skill.id, name: result.skill.name };
		toast.success(t('library.give.created', { name: result.skill.name }), {
			action: { label: t('library.give.action'), onClick: () => giveToAgent.offer(gift) }
		});
	}
</script>

<PageHeader title={t('nav.skills')} library>
	{#snippet actions()}
		<div class="flex items-center gap-2">
			<Button variant="outline" onclick={() => (importOpen = true)}>
				<Upload />{t('skills.import.open')}
			</Button>
			<Button onclick={() => (newOpen = true)}><Plus />{t('skills.new.open')}</Button>
		</div>
	{/snippet}
</PageHeader>

<div class="mx-auto flex max-w-5xl flex-col gap-4 p-4 sm:p-6">
	<div class="relative max-w-sm">
		<Search class="absolute top-2.5 left-2.5 size-4 text-muted-foreground" />
		<Input
			class="pl-8"
			type="search"
			placeholder={t('skills.search')}
			aria-label={t('skills.search')}
			bind:value={search}
		/>
	</div>
	{#if skills.isError}
		<p role="alert" class="text-sm text-destructive">{skills.error?.message}</p>
	{:else if skills.isSuccess && skills.data.length === 0}
		<EmptyState icon={Sparkles} title={t('skills.empty.title')} body={t('skills.empty.body')} />
	{:else if skills.data}
		{#if filtered.length === 0}
			<p class="text-sm text-muted-foreground">{t('skills.noMatch')}</p>
		{/if}
		<ul class="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
			{#each filtered as skill (skill.id)}
				<li>
					<a href="/skills/{skill.id}" class="block h-full" data-testid="skill-card">
						<Card class="flex h-full flex-col gap-2 p-4 transition-colors hover:bg-muted/40">
							<div class="flex items-center justify-between gap-2">
								<span class="truncate font-mono text-sm font-medium">{skill.name}</span>
								<SourceBadge source={skill.source} />
							</div>
							<p class="line-clamp-3 text-sm text-muted-foreground">{skill.description}</p>
							<div
								class="mt-auto flex flex-wrap items-center gap-x-3 text-xs text-muted-foreground"
							>
								<span>{t('skills.version', { version: String(skill.version) })}</span>
								<span>{t('skills.usedByCount', { count: skill.usedByAgents })}</span>
								<AvatarStack agents={usersOf(agents.data, 'skill', skill.id)} />
								{#if !skill.enabled}<span class="font-medium">{t('skills.disabled')}</span>{/if}
							</div>
						</Card>
					</a>
				</li>
			{/each}
		</ul>
	{/if}
</div>

<ImportSkillDialog bind:open={importOpen} onimported={opened} />
<NewSkillDialog bind:open={newOpen} oncreated={opened} />
