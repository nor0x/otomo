<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { FileArchive, TriangleAlert } from '@lucide/svelte';
	import {
		importSkill,
		previewSkill,
		type SkillPreview,
		type SkillWithEtag
	} from '#lib/api/skills.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Import a skill (spec 12 §7, §8): pick a zip, read the full SKILL.md and the file list, then confirm.

	let {
		open = $bindable(false),
		onimported
	}: { open?: boolean; onimported: (result: SkillWithEtag) => void } = $props();

	let file = $state<File | null>(null);
	let preview = $state<SkillPreview | null>(null);
	let replace = $state(false);
	let error = $state('');
	let busy = $state(false);

	$effect(() => {
		if (!open) {
			file = null;
			preview = null;
			replace = false;
			error = '';
		}
	});

	function message(e: unknown): string {
		return e instanceof ApiError ? (e.detail ?? e.title) : String(e);
	}

	async function pick(event: Event & { currentTarget: HTMLInputElement }) {
		file = event.currentTarget.files?.[0] ?? null;
		preview = null;
		error = '';
		if (!file) return;
		busy = true;
		try {
			preview = await previewSkill(file);
		} catch (e) {
			error = message(e);
		} finally {
			busy = false;
		}
	}

	async function confirm() {
		if (!file || !preview) return;
		busy = true;
		error = '';
		try {
			const result = await importSkill(file, replace);
			open = false;
			onimported(result);
		} catch (e) {
			error = message(e);
		} finally {
			busy = false;
		}
	}
</script>

<Dialog bind:open title={t('skills.import.title')} class="max-h-[80vh] max-w-2xl overflow-y-auto">
	<div class="flex flex-col gap-4 p-5" data-testid="import-skill-dialog">
		<h2 class="text-base font-semibold">{t('skills.import.title')}</h2>
		<p class="text-sm text-muted-foreground">{t('skills.import.help')}</p>
		<label class="flex flex-col gap-1.5 text-sm font-medium">
			{t('skills.import.file')}
			<input
				type="file"
				accept=".zip,.skill,application/zip"
				class="text-sm"
				onchange={pick}
				data-testid="skill-file"
			/>
		</label>
		{#if busy && !preview}<p class="text-sm text-muted-foreground">{t('common.loading')}</p>{/if}
		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}

		{#if preview}
			<div class="flex flex-col gap-1">
				<p class="flex items-center gap-2 font-medium">
					<FileArchive class="size-4" />{preview.name}
				</p>
				<p class="text-sm text-muted-foreground">{preview.description}</p>
			</div>
			<p
				class="flex items-start gap-2 rounded-md bg-amber-500/10 p-3 text-sm text-amber-800 dark:text-amber-200"
			>
				<TriangleAlert class="mt-0.5 size-4 shrink-0" />{t('skills.import.warning')}
			</p>
			<div class="flex flex-col gap-1.5">
				<h3 class="text-sm font-medium">SKILL.md</h3>
				<pre
					{@attach scrollable}
					class="max-h-72 overflow-auto rounded-md border bg-muted/40 p-3 text-xs whitespace-pre-wrap"
					data-testid="skill-preview-md">{preview.skillMd}</pre>
			</div>
			<div class="flex flex-col gap-1.5">
				<h3 class="text-sm font-medium">
					{t('skills.import.files', { count: String(preview.files.length) })}
				</h3>
				<ul class="max-h-40 overflow-auto rounded-md border p-2 font-mono text-xs">
					{#each preview.files as f (f.path)}
						<li class="flex justify-between gap-2">
							<span>{f.path}{f.executable ? ' *' : ''}</span>
							<span class="text-muted-foreground">{f.sizeBytes} B</span>
						</li>
					{/each}
				</ul>
			</div>
			{#if preview.existingSkillId}
				<label class="flex items-start gap-2 text-sm">
					<input
						type="checkbox"
						class="mt-1 accent-primary"
						bind:checked={replace}
						data-testid="skill-replace"
					/>
					<span>
						{t('skills.import.replace', { version: String(preview.existingVersion ?? 1) })}
					</span>
				</label>
			{/if}
		{/if}

		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (open = false)}>{t('common.cancel')}</Button>
			<Button
				disabled={!preview || busy || (!!preview.existingSkillId && !replace)}
				onclick={confirm}
				data-testid="skill-import-confirm"
			>
				{t('skills.import.confirm')}
			</Button>
		</div>
	</div>
</Dialog>
