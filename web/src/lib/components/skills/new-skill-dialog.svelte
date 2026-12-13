<script lang="ts">
	import { createSkill, skillNamePattern, type SkillWithEtag } from '#lib/api/skills.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// A new skill written in the UI (Source = Authored); files are added in the editor afterwards.

	let {
		open = $bindable(false),
		oncreated
	}: { open?: boolean; oncreated: (result: SkillWithEtag) => void } = $props();

	let name = $state('');
	let description = $state('');
	let error = $state('');
	let busy = $state(false);

	const nameValid = $derived(skillNamePattern.test(name));

	$effect(() => {
		if (!open) {
			name = '';
			description = '';
			error = '';
		}
	});

	async function create(event: SubmitEvent) {
		event.preventDefault();
		busy = true;
		error = '';
		try {
			const result = await createSkill({
				name,
				description: description.trim(),
				body: t('skills.new.bodyTemplate', { name })
			});
			open = false;
			oncreated(result);
		} catch (e) {
			error = e instanceof ApiError ? (e.detail ?? e.title) : String(e);
		} finally {
			busy = false;
		}
	}
</script>

<Dialog bind:open title={t('skills.new.title')}>
	<form class="flex flex-col gap-4 p-5" onsubmit={create} data-testid="new-skill-dialog">
		<h2 class="text-base font-semibold">{t('skills.new.title')}</h2>
		<div class="flex flex-col gap-1.5">
			<Label for="new-skill-name">{t('skills.field.name')}</Label>
			<Input
				id="new-skill-name"
				bind:value={name}
				autocomplete="off"
				aria-invalid={name !== '' && !nameValid}
				placeholder="pdf-report"
			/>
			<p class="text-xs text-muted-foreground">{t('skills.field.nameHelp')}</p>
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="new-skill-description">{t('skills.field.description')}</Label>
			<textarea
				id="new-skill-description"
				class="min-h-20 rounded-md border border-input bg-surface px-3 py-2 text-sm shadow-xs"
				maxlength="1024"
				bind:value={description}></textarea>
			<p class="text-xs text-muted-foreground">{t('skills.field.descriptionHelp')}</p>
		</div>
		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="ghost" type="button" onclick={() => (open = false)}>
				{t('common.cancel')}
			</Button>
			<Button type="submit" disabled={busy || !nameValid || !description.trim()}>
				{t('skills.new.create')}
			</Button>
		</div>
	</form>
</Dialog>
