<script lang="ts">
	import { createQuery } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { addArtifactToKnowledge, type ArtifactVersion } from '#lib/api/artifacts.ts';
	import { knowledgeQueryKeys, listKnowledgeBases } from '#lib/api/knowledge.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// "Add to knowledge base" (spec 14 §5.5): copies a file of the version into a knowledge base, which ingests it.

	let {
		open = $bindable(false),
		artifactId,
		version
	}: { open?: boolean; artifactId: string; version: ArtifactVersion } = $props();

	const bases = createQuery(() => ({
		queryKey: knowledgeQueryKeys.all,
		queryFn: listKnowledgeBases,
		enabled: open
	}));

	let baseId = $state('');
	let path = $state('');
	let busy = $state(false);
	let error = $state<string | null>(null);

	$effect(() => {
		if (!open) return;
		error = null;
		path = version.entryPath;
	});
	$effect(() => {
		if (!baseId && bases.data?.length) baseId = bases.data[0].id;
	});

	async function submit(event: SubmitEvent) {
		event.preventDefault();
		if (!baseId) return;
		busy = true;
		error = null;
		try {
			await addArtifactToKnowledge(artifactId, version.number, baseId, path || undefined);
			const name = bases.data?.find((b) => b.id === baseId)?.name ?? '';
			toast.success(t('artifacts.toKnowledge.added', { name }));
			open = false;
		} catch (e) {
			error = e instanceof ApiError ? e.title : String(e);
		} finally {
			busy = false;
		}
	}
</script>

<Dialog bind:open title={t('artifacts.toKnowledge.title')}>
	<form class="flex flex-col gap-4 p-5" onsubmit={submit}>
		<h2 class="text-base font-semibold">{t('artifacts.toKnowledge.title')}</h2>
		{#if bases.isSuccess && bases.data.length === 0}
			<p class="text-sm text-muted-foreground">{t('artifacts.toKnowledge.none')}</p>
		{:else}
			<div class="flex flex-col gap-1.5">
				<Label for="artifact-kb">{t('artifacts.toKnowledge.base')}</Label>
				<select
					id="artifact-kb"
					class="h-9 rounded-md border border-input bg-surface px-2 text-sm shadow-xs"
					bind:value={baseId}
				>
					{#each bases.data ?? [] as base (base.id)}
						<option value={base.id}>{base.name}</option>
					{/each}
				</select>
			</div>
			{#if version.files.length > 1}
				<div class="flex flex-col gap-1.5">
					<Label for="artifact-kb-file">{t('artifacts.toKnowledge.file')}</Label>
					<select
						id="artifact-kb-file"
						class="h-9 rounded-md border border-input bg-surface px-2 font-mono text-sm shadow-xs"
						bind:value={path}
					>
						{#each version.files as file (file.path)}
							<option value={file.path}>{file.path}</option>
						{/each}
					</select>
				</div>
			{/if}
		{/if}
		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (open = false)}>{t('common.cancel')}</Button>
			<Button type="submit" disabled={busy || !baseId}>{t('artifacts.toKnowledge.submit')}</Button>
		</div>
	</form>
</Dialog>
