<script lang="ts">
	import { untrack } from 'svelte';
	import { RefreshCw, Save, Trash2 } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import {
		deleteKnowledgeBase,
		parseEntityTypes,
		reindexKnowledgeBase,
		updateKnowledgeBase,
		type KnowledgeBase,
		type KnowledgeBaseWithEtag,
		type ModelRef
	} from '#lib/api/knowledge.ts';
	import { sameModel } from '#lib/api/providers.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import ModelPicker from '#lib/components/providers/model-picker.svelte';
	import { t } from '#lib/i18n/t.ts';

	// Settings of a base (spec 11 §7): embedding model, chunking, graph extraction. A new embedding model waits for a
	// reindex (search keeps using the old vectors until then); chunking changes apply to documents ingested afterwards.

	let {
		kb,
		etag,
		onsaved,
		ondeleted
	}: {
		kb: KnowledgeBase;
		etag: string;
		onsaved: (result?: KnowledgeBaseWithEtag) => void;
		ondeleted: () => void;
	} = $props();

	// The form starts from the base as it was when the tab opened; the detail page remounts it after a save.
	const initial = untrack(() => $state.snapshot(kb));
	let name = $state(initial.name);
	let description = $state(initial.description);
	let model = $state<ModelRef | null>(initial.pendingEmbeddingModel ?? initial.embeddingModel);
	let dimensions = $state<number | null>(
		initial.pendingEmbeddingDimensions ?? initial.embeddingDimensions
	);
	let targetTokens = $state(initial.chunking.targetTokens);
	let overlapTokens = $state(initial.chunking.overlapTokens);
	let splitOnHeadings = $state(initial.chunking.splitOnHeadings);
	let graphEnabled = $state(initial.graphExtraction.enabled ?? false);
	let graphModel = $state<ModelRef | null>(initial.graphExtraction.model ?? null);
	let entityTypes = $state((initial.graphExtraction.entityTypes ?? []).join(', '));
	let busy = $state(false);
	let error = $state('');
	let deleteOpen = $state(false);

	const modelChanged = $derived(!sameModel(model, kb.embeddingModel));

	function message(e: unknown): string {
		return e instanceof ApiError ? (e.detail ?? e.title) : String(e);
	}

	async function save(event: SubmitEvent) {
		event.preventDefault();
		busy = true;
		error = '';
		try {
			const result = await updateKnowledgeBase(kb.id, etag, {
				name: name.trim(),
				description: description.trim(),
				embeddingModel: model,
				// A new model gets its own dimensions (empty: probed); the current model keeps its.
				embeddingDimensions: modelChanged ? dimensions || null : kb.embeddingDimensions,
				chunking: { targetTokens, overlapTokens, splitOnHeadings },
				graphExtraction: {
					enabled: graphEnabled,
					model: graphModel,
					entityTypes: parseEntityTypes(entityTypes)
				}
			});
			toast.success(
				result.base.status === 'NeedsReindex'
					? t('knowledge.settings.savedNeedsReindex')
					: t('knowledge.settings.saved')
			);
			onsaved(result);
		} catch (e) {
			if (e instanceof ApiError && e.status === 412) error = t('knowledge.settings.conflict');
			else error = message(e);
		} finally {
			busy = false;
		}
	}

	async function reindex() {
		busy = true;
		try {
			await reindexKnowledgeBase(kb.id);
			toast.success(t('knowledge.settings.reindexStarted'));
			onsaved();
		} catch (e) {
			toast.error(message(e));
		} finally {
			busy = false;
		}
	}

	async function remove() {
		busy = true;
		try {
			await deleteKnowledgeBase(kb.id);
			deleteOpen = false;
			toast.success(t('knowledge.settings.deleted'));
			ondeleted();
		} catch (e) {
			toast.error(message(e));
		} finally {
			busy = false;
		}
	}
</script>

<div class="flex max-w-2xl flex-col gap-6" data-testid="knowledge-settings">
	{#if kb.status === 'NeedsReindex' || kb.status === 'Error' || kb.status === 'Indexing'}
		<div
			class="flex flex-wrap items-center gap-3 rounded-md border bg-muted/40 p-3 text-sm"
			role="status"
		>
			<span class="flex-1">
				{kb.status === 'Indexing'
					? t('knowledge.settings.indexing')
					: kb.status === 'Error'
						? t('knowledge.settings.reindexFailed')
						: t('knowledge.settings.needsReindex')}
			</span>
			{#if kb.status !== 'Indexing'}
				<Button size="sm" disabled={busy} onclick={reindex}>
					<RefreshCw />{t('knowledge.settings.reindex')}
				</Button>
			{/if}
		</div>
	{/if}

	<form class="flex flex-col gap-6" onsubmit={save}>
		<section class="flex flex-col gap-3">
			<div class="flex flex-col gap-1.5">
				<Label for="kb-settings-name">{t('knowledge.field.name')}</Label>
				<Input id="kb-settings-name" bind:value={name} maxlength={100} />
			</div>
			<div class="flex flex-col gap-1.5">
				<Label for="kb-settings-description">{t('knowledge.field.description')}</Label>
				<textarea
					id="kb-settings-description"
					class="min-h-16 rounded-md border border-input bg-surface px-3 py-2 text-sm shadow-xs"
					maxlength="500"
					bind:value={description}></textarea>
			</div>
		</section>

		<section class="flex flex-col gap-3">
			<h3 class="font-medium">{t('knowledge.settings.embeddings')}</h3>
			<div class="flex flex-col gap-1.5">
				<Label for="kb-settings-model">{t('knowledge.field.embeddingModel')}</Label>
				<ModelPicker id="kb-settings-model" capability="embedding" bind:value={model} />
			</div>
			<div class="flex w-40 flex-col gap-1.5">
				<Label for="kb-settings-dimensions">{t('knowledge.field.dimensions')}</Label>
				<Input
					id="kb-settings-dimensions"
					type="number"
					min={8}
					max={8192}
					bind:value={dimensions}
					disabled={!modelChanged}
				/>
			</div>
			<p class="text-xs text-muted-foreground">{t('knowledge.settings.embeddingHelp')}</p>
		</section>

		<section class="flex flex-col gap-3">
			<h3 class="font-medium">{t('knowledge.settings.chunking')}</h3>
			<div class="flex flex-wrap gap-3">
				<div class="flex w-40 flex-col gap-1.5">
					<Label for="kb-settings-target">{t('knowledge.field.targetTokens')}</Label>
					<Input
						id="kb-settings-target"
						type="number"
						min={100}
						max={4000}
						bind:value={targetTokens}
					/>
				</div>
				<div class="flex w-40 flex-col gap-1.5">
					<Label for="kb-settings-overlap">{t('knowledge.field.overlapTokens')}</Label>
					<Input id="kb-settings-overlap" type="number" min={0} bind:value={overlapTokens} />
				</div>
			</div>
			<label class="flex items-center gap-2 text-sm">
				<input type="checkbox" class="accent-primary" bind:checked={splitOnHeadings} />
				{t('knowledge.field.splitOnHeadings')}
			</label>
			<p class="text-xs text-muted-foreground">{t('knowledge.settings.chunkingHelp')}</p>
		</section>

		<section class="flex flex-col gap-3">
			<h3 class="font-medium">{t('knowledge.settings.graph')}</h3>
			<label class="flex items-center gap-2 text-sm">
				<input type="checkbox" class="accent-primary" bind:checked={graphEnabled} />
				{t('knowledge.field.graphEnabled')}
			</label>
			{#if graphEnabled}
				<div class="flex flex-col gap-1.5">
					<Label for="kb-settings-graph-model">{t('knowledge.field.graphModel')}</Label>
					<ModelPicker id="kb-settings-graph-model" bind:value={graphModel} />
					<p class="text-xs text-muted-foreground">{t('knowledge.field.graphModelHelp')}</p>
				</div>
				<div class="flex flex-col gap-1.5">
					<Label for="kb-settings-types">{t('knowledge.field.entityTypes')}</Label>
					<Input id="kb-settings-types" bind:value={entityTypes} />
					<p class="text-xs text-muted-foreground">{t('knowledge.field.entityTypesHelp')}</p>
				</div>
			{/if}
		</section>

		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
		<div class="flex flex-wrap justify-between gap-2">
			<Button type="button" variant="outline" onclick={() => (deleteOpen = true)}>
				<Trash2 />{t('knowledge.settings.delete')}
			</Button>
			<Button type="submit" disabled={busy || !name.trim()}>
				<Save />{t('knowledge.settings.save')}
			</Button>
		</div>
	</form>
</div>

<Dialog bind:open={deleteOpen} title={t('knowledge.settings.deleteTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('knowledge.settings.deleteTitle')}</h2>
		<p class="text-sm">
			{kb.usedBy.length
				? t('knowledge.settings.deleteInUse', { agents: kb.usedBy.join(', ') })
				: t('knowledge.settings.deleteBody', { name: kb.name })}
		</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (deleteOpen = false)}>{t('common.cancel')}</Button>
			<Button variant="destructive" disabled={busy || kb.usedBy.length > 0} onclick={remove}>
				{t('knowledge.settings.delete')}
			</Button>
		</div>
	</div>
</Dialog>
