<script lang="ts">
	import {
		createKnowledgeBase,
		type KnowledgeBaseWithEtag,
		type ModelRef
	} from '#lib/api/knowledge.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import ModelPicker from '#lib/components/providers/model-picker.svelte';
	import { t } from '#lib/i18n/t.ts';

	// A new knowledge base: name, description and embedding model (empty: the workspace default). Chunking and graph
	// extraction are changed in its settings afterwards.

	let {
		open = $bindable(false),
		oncreated
	}: { open?: boolean; oncreated: (result: KnowledgeBaseWithEtag) => void } = $props();

	let name = $state('');
	let description = $state('');
	let model = $state<ModelRef | null>(null);
	let error = $state('');
	let busy = $state(false);

	$effect(() => {
		if (!open) {
			name = '';
			description = '';
			model = null;
			error = '';
		}
	});

	async function create(event: SubmitEvent) {
		event.preventDefault();
		busy = true;
		error = '';
		try {
			const result = await createKnowledgeBase({
				name: name.trim(),
				description: description.trim() || null,
				embeddingModel: model,
				embeddingDimensions: null,
				chunking: null,
				graphExtraction: null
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

<Dialog bind:open title={t('knowledge.new.title')}>
	<form class="flex flex-col gap-4 p-5" onsubmit={create} data-testid="new-knowledge-base-dialog">
		<h2 class="text-base font-semibold">{t('knowledge.new.title')}</h2>
		<div class="flex flex-col gap-1.5">
			<Label for="new-kb-name">{t('knowledge.field.name')}</Label>
			<Input id="new-kb-name" bind:value={name} maxlength={100} autocomplete="off" />
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="new-kb-description">{t('knowledge.field.description')}</Label>
			<textarea
				id="new-kb-description"
				class="min-h-16 rounded-md border border-input bg-surface px-3 py-2 text-sm shadow-xs"
				maxlength="500"
				bind:value={description}></textarea>
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="new-kb-model">{t('knowledge.field.embeddingModel')}</Label>
			<ModelPicker id="new-kb-model" capability="embedding" bind:value={model} />
			<p class="text-xs text-muted-foreground">{t('knowledge.field.embeddingModelHelp')}</p>
		</div>
		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="ghost" type="button" onclick={() => (open = false)}>
				{t('common.cancel')}
			</Button>
			<Button type="submit" disabled={busy || !name.trim()}>{t('knowledge.new.create')}</Button>
		</div>
	</form>
</Dialog>
