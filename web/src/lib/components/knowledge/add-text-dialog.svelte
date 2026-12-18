<script lang="ts">
	import { addText, type KnowledgeDocument } from '#lib/api/knowledge.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// "Add text": a Markdown document written or pasted in the UI.

	let {
		open = $bindable(false),
		knowledgeBaseId,
		onadded
	}: {
		open?: boolean;
		knowledgeBaseId: string;
		onadded: (document: KnowledgeDocument) => void;
	} = $props();

	let title = $state('');
	let markdown = $state('');
	let error = $state('');
	let busy = $state(false);

	$effect(() => {
		if (!open) {
			title = '';
			markdown = '';
			error = '';
		}
	});

	async function submit(event: SubmitEvent) {
		event.preventDefault();
		busy = true;
		error = '';
		try {
			const document = await addText(knowledgeBaseId, title.trim(), markdown);
			open = false;
			onadded(document);
		} catch (e) {
			error = e instanceof ApiError ? (e.detail ?? e.title) : String(e);
		} finally {
			busy = false;
		}
	}
</script>

<Dialog bind:open title={t('knowledge.addText.title')} class="max-w-2xl">
	<form class="flex flex-col gap-4 p-5" onsubmit={submit} data-testid="add-text-dialog">
		<h2 class="text-base font-semibold">{t('knowledge.addText.title')}</h2>
		<div class="flex flex-col gap-1.5">
			<Label for="kb-add-text-title">{t('knowledge.addText.documentTitle')}</Label>
			<Input id="kb-add-text-title" bind:value={title} maxlength={300} autocomplete="off" />
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="kb-add-text-markdown">{t('knowledge.addText.markdown')}</Label>
			<textarea
				id="kb-add-text-markdown"
				class="min-h-60 rounded-md border border-input bg-surface px-3 py-2 font-mono text-sm shadow-xs"
				bind:value={markdown}></textarea>
		</div>
		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="ghost" type="button" onclick={() => (open = false)}>
				{t('common.cancel')}
			</Button>
			<Button type="submit" disabled={busy || !title.trim() || !markdown.trim()}>
				{t('knowledge.addText.add')}
			</Button>
		</div>
	</form>
</Dialog>
