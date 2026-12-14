<script lang="ts">
	import { addUrl, type KnowledgeDocument } from '#lib/api/knowledge.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// "Add URL": the server fetches the page (public addresses only, spec 11 §9.1) and ingests it.

	let {
		open = $bindable(false),
		knowledgeBaseId,
		onadded
	}: {
		open?: boolean;
		knowledgeBaseId: string;
		onadded: (document: KnowledgeDocument) => void;
	} = $props();

	let url = $state('');
	let error = $state('');
	let busy = $state(false);

	const valid = $derived(/^https?:\/\/\S+$/i.test(url.trim()));

	$effect(() => {
		if (!open) {
			url = '';
			error = '';
		}
	});

	async function submit(event: SubmitEvent) {
		event.preventDefault();
		busy = true;
		error = '';
		try {
			const document = await addUrl(knowledgeBaseId, url.trim());
			open = false;
			onadded(document);
		} catch (e) {
			error = e instanceof ApiError ? (e.detail ?? e.title) : String(e);
		} finally {
			busy = false;
		}
	}
</script>

<Dialog bind:open title={t('knowledge.addUrl.title')}>
	<form class="flex flex-col gap-4 p-5" onsubmit={submit} data-testid="add-url-dialog">
		<h2 class="text-base font-semibold">{t('knowledge.addUrl.title')}</h2>
		<div class="flex flex-col gap-1.5">
			<Label for="kb-add-url">{t('knowledge.addUrl.url')}</Label>
			<Input
				id="kb-add-url"
				type="url"
				bind:value={url}
				placeholder="https://example.com/handbook"
				autocomplete="off"
			/>
			<p class="text-xs text-muted-foreground">{t('knowledge.addUrl.help')}</p>
		</div>
		{#if error}<p role="alert" class="text-sm text-destructive">{error}</p>{/if}
		<div class="flex justify-end gap-2">
			<Button variant="ghost" type="button" onclick={() => (open = false)}>
				{t('common.cancel')}
			</Button>
			<Button type="submit" disabled={busy || !valid}>{t('knowledge.addUrl.add')}</Button>
		</div>
	</form>
</Dialog>
