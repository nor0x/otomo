<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import { page } from '$app/state';
	import PageHeader from '#lib/components/common/page-header.svelte';
	import SkillEditor from '#lib/components/skills/skill-editor.svelte';
	import { getSkill, skillQueryKeys } from '#lib/api/skills.ts';
	import { t } from '#lib/i18n/t.ts';

	const id = $derived(page.params.id ?? '');
	const skill = createQuery(() => ({
		queryKey: skillQueryKeys.detail(id),
		queryFn: () => getSkill(id)
	}));
</script>

<PageHeader title={skill.data?.skill.name ?? t('nav.skills')} />

<div class="mx-auto flex max-w-6xl flex-col gap-4 p-4 sm:p-6">
	{#if skill.isError}
		<p role="alert" class="text-sm text-destructive">{skill.error?.message}</p>
	{:else if skill.data}
		{#key skill.data.skill.id}
			<SkillEditor initial={skill.data} />
		{/key}
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</div>
