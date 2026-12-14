<script lang="ts">
	import { FileText, Link, MoreHorizontal, RefreshCw, Rows3, Trash2, Upload } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import {
		deleteDocument,
		formatSize,
		knowledgeQueryKeys,
		listDocuments,
		reingestDocument,
		uploadDocuments,
		type KnowledgeBase,
		type KnowledgeDocument
	} from '#lib/api/knowledge.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Menu, { type MenuItem } from '#lib/components/ui/menu.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import AddTextDialog from './add-text-dialog.svelte';
	import AddUrlDialog from './add-url-dialog.svelte';
	import ChunksDialog from './chunks-dialog.svelte';
	import StatusChip from './status-chip.svelte';

	// Documents of a base (spec 11 §7): drop zone, "Add URL", "Add text" and the documents table. Status chips update
	// live: the detail page refreshes the documents query on `knowledge.document` events.

	let { kb }: { kb: KnowledgeBase } = $props();

	const queryClient = useQueryClient();
	const documents = createQuery(() => ({
		queryKey: knowledgeQueryKeys.documents(kb.id),
		queryFn: () => listDocuments(kb.id)
	}));

	let dragging = $state(false);
	let uploading = $state(false);
	let urlOpen = $state(false);
	let textOpen = $state(false);
	let chunksOpen = $state(false);
	let chunksOf = $state<KnowledgeDocument | null>(null);
	let deleting = $state<KnowledgeDocument | null>(null);
	let deleteOpen = $state(false);
	let fileInput = $state<HTMLInputElement | null>(null);

	async function refresh() {
		await queryClient.invalidateQueries({ queryKey: knowledgeQueryKeys.documents(kb.id) });
		await queryClient.invalidateQueries({ queryKey: knowledgeQueryKeys.detail(kb.id) });
		await queryClient.invalidateQueries({ queryKey: knowledgeQueryKeys.all, exact: true });
	}

	function failed(error: unknown) {
		toast.error(error instanceof ApiError ? (error.detail ?? error.title) : String(error));
	}

	async function upload(files: File[]) {
		if (files.length === 0) return;
		uploading = true;
		try {
			const added = await uploadDocuments(kb.id, files);
			toast.success(t('knowledge.documents.uploaded', { count: String(added.length) }));
		} catch (error) {
			failed(error);
		} finally {
			uploading = false;
			await refresh();
		}
	}

	function dropped(event: DragEvent) {
		event.preventDefault();
		dragging = false;
		void upload([...(event.dataTransfer?.files ?? [])]);
	}

	async function act(action: () => Promise<void>, done: string) {
		try {
			await action();
			toast.success(done);
		} catch (error) {
			failed(error);
		} finally {
			await refresh();
		}
	}

	function itemsFor(document: KnowledgeDocument): MenuItem[] {
		return [
			{
				label: t('knowledge.documents.viewChunks'),
				icon: Rows3,
				disabled: document.status !== 'Ready',
				onselect: () => {
					chunksOf = document;
					chunksOpen = true;
				}
			},
			{
				label: t('knowledge.documents.reingest'),
				icon: RefreshCw,
				onselect: () =>
					void act(() => reingestDocument(kb.id, document.id), t('knowledge.documents.reingesting'))
			},
			{
				label: t('knowledge.documents.delete'),
				icon: Trash2,
				destructive: true,
				onselect: () => {
					deleting = document;
					deleteOpen = true;
				}
			}
		];
	}

	function source(document: KnowledgeDocument): string {
		return document.sourceKind === 'Url'
			? (document.sourceUri ?? '')
			: (document.fileName ?? t(`knowledge.source.${document.sourceKind}`));
	}
</script>

<div class="flex flex-col gap-4" data-testid="knowledge-documents">
	<div
		role="region"
		aria-label={t('knowledge.documents.dropZone')}
		class={cn(
			'flex flex-col items-center gap-3 rounded-lg border-2 border-dashed p-6 text-center transition-colors',
			dragging ? 'border-primary bg-primary/5' : 'border-border'
		)}
		ondragover={(e) => {
			e.preventDefault();
			dragging = true;
		}}
		ondragleave={() => (dragging = false)}
		ondrop={dropped}
		data-testid="knowledge-drop-zone"
	>
		<Upload class="size-6 text-muted-foreground" />
		<p class="text-sm text-muted-foreground">{t('knowledge.documents.dropHelp')}</p>
		<div class="flex flex-wrap justify-center gap-2">
			<Button variant="outline" disabled={uploading} onclick={() => fileInput?.click()}>
				<Upload />{uploading ? t('knowledge.documents.uploading') : t('knowledge.documents.choose')}
			</Button>
			<Button variant="outline" onclick={() => (urlOpen = true)}>
				<Link />{t('knowledge.addUrl.open')}
			</Button>
			<Button variant="outline" onclick={() => (textOpen = true)}>
				<FileText />{t('knowledge.addText.open')}
			</Button>
		</div>
		<input
			bind:this={fileInput}
			type="file"
			multiple
			class="hidden"
			data-testid="knowledge-file-input"
			onchange={(e) => {
				const files = [...(e.currentTarget.files ?? [])];
				e.currentTarget.value = '';
				void upload(files);
			}}
		/>
	</div>

	{#if documents.isError}
		<p role="alert" class="text-sm text-destructive">{documents.error?.message}</p>
	{:else if documents.data}
		{#if documents.data.length === 0}
			<p class="text-sm text-muted-foreground">{t('knowledge.documents.none')}</p>
		{:else}
			<div class="overflow-x-auto rounded-md border">
				<table class="w-full text-sm">
					<thead class="bg-muted/50 text-left text-xs text-muted-foreground">
						<tr>
							<th class="px-3 py-2 font-medium">{t('knowledge.documents.document')}</th>
							<th class="px-3 py-2 font-medium">{t('knowledge.documents.status')}</th>
							<th class="px-3 py-2 text-right font-medium">{t('knowledge.documents.size')}</th>
							<th class="px-3 py-2 text-right font-medium">{t('knowledge.documents.chunks')}</th>
							<th class="w-10 px-3 py-2">
								<span class="sr-only">{t('knowledge.documents.actions')}</span>
							</th>
						</tr>
					</thead>
					<tbody class="divide-y">
						{#each documents.data as document (document.id)}
							<tr data-testid="knowledge-document-row" data-document-id={document.id}>
								<td class="max-w-80 px-3 py-2">
									<div class="truncate font-medium">{document.title}</div>
									<div class="truncate text-xs text-muted-foreground">{source(document)}</div>
								</td>
								<td class="px-3 py-2">
									<StatusChip status={document.status} title={document.errorMessage ?? undefined} />
									{#if document.status === 'Failed' && document.errorMessage}
										<p class="mt-1 max-w-72 text-xs text-destructive">{document.errorMessage}</p>
									{/if}
								</td>
								<td class="px-3 py-2 text-right whitespace-nowrap text-muted-foreground">
									{formatSize(document.sizeBytes)}
								</td>
								<td class="px-3 py-2 text-right text-muted-foreground">{document.chunkCount}</td>
								<td class="px-3 py-2">
									<Menu items={itemsFor(document)}>
										{#snippet trigger({ props })}
											<Button
												{...props}
												variant="ghost"
												size="icon"
												aria-label={t('knowledge.documents.actions')}
											>
												<MoreHorizontal />
											</Button>
										{/snippet}
									</Menu>
								</td>
							</tr>
						{/each}
					</tbody>
				</table>
			</div>
		{/if}
	{:else}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{/if}
</div>

<AddUrlDialog bind:open={urlOpen} knowledgeBaseId={kb.id} onadded={() => void refresh()} />
<AddTextDialog bind:open={textOpen} knowledgeBaseId={kb.id} onadded={() => void refresh()} />
<ChunksDialog bind:open={chunksOpen} knowledgeBaseId={kb.id} document={chunksOf} />

<Dialog bind:open={deleteOpen} title={t('knowledge.documents.deleteTitle')}>
	<div class="flex flex-col gap-4 p-5">
		<h2 class="text-base font-semibold">{t('knowledge.documents.deleteTitle')}</h2>
		<p class="text-sm">{t('knowledge.documents.deleteBody', { title: deleting?.title ?? '' })}</p>
		<div class="flex justify-end gap-2">
			<Button variant="ghost" onclick={() => (deleteOpen = false)}>{t('common.cancel')}</Button>
			<Button
				variant="destructive"
				onclick={() => {
					const document = deleting!;
					deleteOpen = false;
					void act(() => deleteDocument(kb.id, document.id), t('knowledge.documents.deleted'));
				}}
			>
				{t('knowledge.documents.delete')}
			</Button>
		</div>
	</div>
</Dialog>
