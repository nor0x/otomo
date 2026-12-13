<script lang="ts">
	import { untrack } from 'svelte';
	import { ArrowLeft, Copy, Download, FilePlus, FileText, Folder, Trash2 } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { useQueryClient } from '@tanstack/svelte-query';
	import { goto } from '$app/navigation';
	import {
		deleteSkill,
		deleteSkillFile,
		duplicateSkill,
		exportSkill,
		fileTree,
		readSkillFile,
		saveSkillFile,
		setSkillEnabled,
		skillBody,
		skillMdPath,
		skillNamePattern,
		skillQueryKeys,
		updateSkillDescription,
		type SkillWithEtag
	} from '#lib/api/skills.ts';
	import { saveBlob } from '#lib/api/sandboxes.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Markdown from '#lib/components/markdown/markdown.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import SourceBadge from './source-badge.svelte';

	// Skill detail (spec 12 §7): file tree + editor for text files, rendered SKILL.md preview, description, validation
	// messages, enable, export, duplicate and delete. Built-in skills are read-only ("Duplicate to edit").

	let { initial }: { initial: SkillWithEtag } = $props();

	const queryClient = useQueryClient();
	let current = $state(untrack(() => initial));
	const skill = $derived(current.skill);
	const readOnly = $derived(skill.source === 'BuiltIn');

	let description = $state(untrack(() => initial.skill.description));
	let selected = $state(skillMdPath);
	let content = $state('');
	let loadedContent = $state('');
	let loading = $state(false);
	let preview = $state(true);
	let error = $state('');
	let busy = $state(false);
	let newFileOpen = $state(false);
	let newFilePath = $state('');
	let duplicateOpen = $state(false);
	let duplicateName = $state('');
	let deleteOpen = $state(false);

	const tree = $derived(fileTree(skill.files));
	const selectedFile = $derived(skill.files.find((f) => f.path === selected) ?? null);
	const fileDirty = $derived(content !== loadedContent);

	function message(e: unknown): string {
		return e instanceof ApiError ? (e.detail ?? e.title) : String(e);
	}

	async function changed(result: SkillWithEtag) {
		current = result;
		queryClient.setQueryData(skillQueryKeys.detail(result.skill.id), result);
		await queryClient.invalidateQueries({ queryKey: skillQueryKeys.all, exact: true });
	}

	// Load the selected file (SKILL.md comes with the skill).
	$effect(() => {
		const path = selected;
		const file = selectedFile;
		const id = skill.id;
		const version = skill.version;
		error = '';
		if (!file) {
			content = loadedContent = '';
			return;
		}
		if (path === skillMdPath) {
			content = loadedContent = untrack(() => skill.skillMd);
			return;
		}
		if (!file.isText) {
			content = loadedContent = '';
			return;
		}
		loading = true;
		readSkillFile(id, path)
			.then(
				(text) => {
					if (selected === path && skill.version === version) content = loadedContent = text;
				},
				(e) => (error = message(e))
			)
			.finally(() => (loading = false));
	});

	async function run(action: () => Promise<void>) {
		busy = true;
		error = '';
		try {
			await action();
		} catch (e) {
			error = message(e);
			if (e instanceof ApiError && e.status === 412) toast.error(t('skills.editor.conflict'));
		} finally {
			busy = false;
		}
	}

	const saveDescription = () =>
		run(async () => {
			await changed(await updateSkillDescription(skill.id, current.etag, description.trim()));
			toast.success(t('skills.editor.saved'));
		});

	const saveFile = () =>
		run(async () => {
			await changed(await saveSkillFile(skill.id, current.etag, selected, content));
			loadedContent = content;
			if (selected === skillMdPath) description = current.skill.description;
			toast.success(t('skills.editor.saved'));
		});

	const removeFile = () =>
		run(async () => {
			await changed(await deleteSkillFile(skill.id, current.etag, selected));
			selected = skillMdPath;
		});

	const addFile = (event: SubmitEvent) => {
		event.preventDefault();
		const path = newFilePath.trim().replace(/^\/+/, '');
		void run(async () => {
			await changed(await saveSkillFile(skill.id, current.etag, path, ''));
			newFileOpen = false;
			newFilePath = '';
			selected = path;
		});
	};

	const toggleEnabled = (enabled: boolean) =>
		run(async () => {
			await setSkillEnabled(skill.id, enabled);
			current = { ...current, skill: { ...current.skill, enabled } };
			await queryClient.invalidateQueries({ queryKey: skillQueryKeys.all });
		});

	const download = () =>
		run(async () => {
			const { blob, fileName } = await exportSkill(skill.id);
			saveBlob(blob, fileName);
		});

	const duplicate = (event: SubmitEvent) => {
		event.preventDefault();
		void run(async () => {
			const copy = await duplicateSkill(skill.id, duplicateName.trim());
			duplicateOpen = false;
			await queryClient.invalidateQueries({ queryKey: skillQueryKeys.all });
			toast.success(t('skills.editor.duplicated', { name: copy.skill.name }));
			await goto(`/skills/${copy.skill.id}`);
		});
	};

	const remove = () =>
		run(async () => {
			await deleteSkill(skill.id);
			deleteOpen = false;
			await queryClient.invalidateQueries({ queryKey: skillQueryKeys.all });
			await goto('/skills');
		});

	const textarea =
		'min-h-80 w-full rounded-md border border-input bg-surface p-3 font-mono text-xs shadow-xs read-only:bg-muted/40';
</script>

<div class="flex flex-col gap-4" data-testid="skill-editor">
	<div class="flex flex-wrap items-center gap-2">
		<Button variant="ghost" size="icon" href="/skills" aria-label={t('skills.editor.back')}>
			<ArrowLeft />
		</Button>
		<h2 class="font-mono text-lg font-semibold">{skill.name}</h2>
		<SourceBadge source={skill.source} />
		<span class="text-xs text-muted-foreground">
			{t('skills.version', { version: String(skill.version) })}
		</span>
		<div class="ml-auto flex flex-wrap items-center gap-2">
			<label class="flex items-center gap-2 text-sm">
				<input
					type="checkbox"
					class="accent-primary"
					checked={skill.enabled}
					disabled={busy}
					onchange={(e) => toggleEnabled(e.currentTarget.checked)}
					data-testid="skill-enabled"
				/>
				{t('skills.editor.enabled')}
			</label>
			<Button variant="outline" size="sm" onclick={download}>
				<Download />{t('skills.editor.export')}
			</Button>
			<Button
				variant="outline"
				size="sm"
				onclick={() => {
					duplicateName = `${skill.name}-copy`.slice(0, 64);
					duplicateOpen = true;
				}}
			>
				<Copy />{t('skills.editor.duplicate')}
			</Button>
			{#if !readOnly}
				<Button variant="outline" size="sm" onclick={() => (deleteOpen = true)}>
					<Trash2 />{t('skills.editor.delete')}
				</Button>
			{/if}
		</div>
	</div>

	{#if readOnly}
		<p class="rounded-md bg-muted p-3 text-sm" data-testid="skill-read-only">
			{t('skills.editor.readOnly')}
		</p>
	{/if}
	{#if error}<p role="alert" class="text-sm text-destructive" data-testid="skill-error">
			{error}
		</p>{/if}

	<div class="grid gap-4 lg:grid-cols-[1fr_16rem]">
		<Card class="flex flex-col gap-2 p-4">
			<Label for="skill-description">{t('skills.field.description')}</Label>
			<textarea
				id="skill-description"
				class="min-h-20 rounded-md border border-input bg-surface px-3 py-2 text-sm shadow-xs read-only:bg-muted/40"
				maxlength="1024"
				readonly={readOnly}
				bind:value={description}
				data-testid="skill-description"></textarea>
			<p class="text-xs text-muted-foreground">{t('skills.field.descriptionHelp')}</p>
			{#if !readOnly}
				<div>
					<Button
						size="sm"
						disabled={busy || !description.trim() || description.trim() === skill.description}
						onclick={saveDescription}
						data-testid="skill-save-description"
					>
						{t('skills.editor.saveDescription')}
					</Button>
				</div>
			{/if}
		</Card>
		<Card class="flex flex-col gap-2 p-4 text-sm">
			<h3 class="font-medium">{t('skills.editor.usedBy')}</h3>
			{#if skill.usedBy.length === 0}
				<p class="text-muted-foreground">{t('skills.editor.unused')}</p>
			{:else}
				<ul class="list-inside list-disc" data-testid="skill-used-by">
					{#each skill.usedBy as name (name)}<li>{name}</li>{/each}
				</ul>
			{/if}
			{#if skill.allowedTools.length > 0}
				<h3 class="mt-2 font-medium">{t('skills.editor.allowedTools')}</h3>
				<p class="font-mono text-xs">{skill.allowedTools.join(', ')}</p>
				<p class="text-xs text-muted-foreground">{t('skills.editor.allowedToolsHelp')}</p>
			{/if}
		</Card>
	</div>

	<Card class="grid gap-0 overflow-hidden p-0 md:grid-cols-[14rem_1fr]">
		<nav
			class="flex flex-col border-b p-2 md:border-r md:border-b-0"
			aria-label={t('skills.editor.files')}
		>
			<div class="flex items-center justify-between px-2 py-1">
				<h3 class="text-sm font-medium">{t('skills.editor.files')}</h3>
				{#if !readOnly}
					<Button
						variant="ghost"
						size="icon"
						class="size-7"
						aria-label={t('skills.editor.newFile')}
						onclick={() => (newFileOpen = true)}
					>
						<FilePlus class="size-4" />
					</Button>
				{/if}
			</div>
			<ul class="flex flex-col text-sm" data-testid="skill-files">
				{#each tree as row (row.path)}
					<li>
						{#if row.file}
							<button
								type="button"
								class={cn(
									'flex w-full items-center gap-1.5 rounded px-2 py-1 text-left font-mono text-xs hover:bg-muted',
									selected === row.path && 'bg-accent text-accent-foreground'
								)}
								style="padding-left: {0.5 + row.depth}rem"
								aria-current={selected === row.path ? 'true' : undefined}
								onclick={() => {
									if (!fileDirty || confirm(t('skills.editor.discardFile'))) selected = row.path;
								}}
							>
								<FileText class="size-3.5 shrink-0" />{row.name}
							</button>
						{:else}
							<span
								class="flex items-center gap-1.5 px-2 py-1 font-mono text-xs text-muted-foreground"
								style="padding-left: {0.5 + row.depth}rem"
							>
								<Folder class="size-3.5 shrink-0" />{row.name}
							</span>
						{/if}
					</li>
				{/each}
			</ul>
		</nav>

		<section class="flex min-w-0 flex-col gap-2 p-4">
			<div class="flex flex-wrap items-center gap-2">
				<h3 class="font-mono text-sm font-medium" data-testid="skill-file-path">{selected}</h3>
				{#if selectedFile?.executable}
					<span class="text-xs text-muted-foreground">{t('skills.editor.executable')}</span>
				{/if}
				<div class="ml-auto flex items-center gap-2">
					{#if selected === skillMdPath}
						<Button variant="ghost" size="sm" onclick={() => (preview = !preview)}>
							{preview ? t('skills.editor.edit') : t('skills.editor.preview')}
						</Button>
					{/if}
					{#if !readOnly && selected !== skillMdPath && selectedFile}
						<Button variant="ghost" size="sm" disabled={busy} onclick={removeFile}>
							<Trash2 />{t('skills.editor.deleteFile')}
						</Button>
					{/if}
					{#if !readOnly && selectedFile?.isText && !(selected === skillMdPath && preview)}
						<Button
							size="sm"
							disabled={busy || !fileDirty}
							onclick={saveFile}
							data-testid="skill-save-file"
						>
							{t('skills.editor.saveFile')}
						</Button>
					{/if}
				</div>
			</div>
			{#if selectedFile && !selectedFile.isText}
				<p class="text-sm text-muted-foreground">
					{t('skills.editor.binary', { size: String(selectedFile.sizeBytes) })}
				</p>
			{:else if selected === skillMdPath && preview}
				<div class="rounded-md border p-4" data-testid="skill-md-preview">
					<Markdown source={skillBody(content)} />
				</div>
			{:else if loading}
				<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
			{:else}
				<textarea
					class={textarea}
					aria-label={selected}
					readonly={readOnly}
					spellcheck="false"
					bind:value={content}
					data-testid="skill-file-content"></textarea>
				{#if selected === skillMdPath && !readOnly}
					<p class="text-xs text-muted-foreground">{t('skills.editor.skillMdHelp')}</p>
				{/if}
			{/if}
		</section>
	</Card>
</div>

<Dialog bind:open={newFileOpen} title={t('skills.editor.newFile')}>
	<form class="flex flex-col gap-4 p-5" onsubmit={addFile}>
		<h2 class="text-base font-semibold">{t('skills.editor.newFile')}</h2>
		<div class="flex flex-col gap-1.5">
			<Label for="skill-new-file">{t('skills.editor.newFilePath')}</Label>
			<Input
				id="skill-new-file"
				bind:value={newFilePath}
				placeholder="references/style.md"
				autocomplete="off"
			/>
			<p class="text-xs text-muted-foreground">{t('skills.editor.newFileHelp')}</p>
		</div>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" type="button" onclick={() => (newFileOpen = false)}>
				{t('common.cancel')}
			</Button>
			<Button type="submit" disabled={busy || !newFilePath.trim()}>
				{t('skills.editor.createFile')}
			</Button>
		</div>
	</form>
</Dialog>

<Dialog bind:open={duplicateOpen} title={t('skills.editor.duplicate')}>
	<form class="flex flex-col gap-4 p-5" onsubmit={duplicate}>
		<h2 class="text-base font-semibold">{t('skills.editor.duplicate')}</h2>
		<div class="flex flex-col gap-1.5">
			<Label for="skill-duplicate-name">{t('skills.field.name')}</Label>
			<Input id="skill-duplicate-name" bind:value={duplicateName} autocomplete="off" />
			<p class="text-xs text-muted-foreground">{t('skills.field.nameHelp')}</p>
		</div>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" type="button" onclick={() => (duplicateOpen = false)}>
				{t('common.cancel')}
			</Button>
			<Button type="submit" disabled={busy || !skillNamePattern.test(duplicateName.trim())}>
				{t('skills.editor.duplicate')}
			</Button>
		</div>
	</form>
</Dialog>

<Dialog bind:open={deleteOpen} title={t('skills.editor.deleteTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('skills.editor.deleteTitle')}</h2>
		<p class="text-sm">
			{skill.usedBy.length > 0
				? t('skills.editor.deleteInUse', { agents: skill.usedBy.join(', ') })
				: t('skills.editor.deleteBody', { name: skill.name })}
		</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (deleteOpen = false)}>{t('common.cancel')}</Button>
			<Button variant="destructive" disabled={busy || skill.usedBy.length > 0} onclick={remove}>
				{t('skills.editor.delete')}
			</Button>
		</div>
	</div>
</Dialog>
