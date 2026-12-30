<script lang="ts">
	import { ArrowUp, Download, File as FileIcon, Folder, RefreshCw, Upload } from '@lucide/svelte';
	import { toast } from 'svelte-sonner';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { untrack } from 'svelte';
	import {
		baseName,
		downloadFile,
		formatBytes,
		joinPath,
		listFiles,
		maxPreviewBytes,
		parentPath,
		previewKind,
		queryKeys,
		readFile,
		uploadToSandbox,
		workspacePath,
		type SandboxFile
	} from '#lib/api/sandboxes.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// The sandbox's files (spec 09 §7): browse from the workspace, preview text and images, download, and upload by
	// drag and drop. File contents are untrusted: text is shown as text, images as blob URLs, nothing is rendered.

	let {
		sandboxId,
		reveal = null,
		class: className
	}: {
		sandboxId: string;
		/** A file to show: its folder opens with it selected (`?path=` of the Files tab, e.g. a saved screenshot). */
		reveal?: string | null;
		class?: string;
	} = $props();

	const queryClient = useQueryClient();
	let path = $state(workspacePath);
	/** The file of `reveal` to select once its folder is listed. */
	let pending = $state<string | null>(null);
	let selected = $state.raw<SandboxFile | null>(null);
	let preview = $state<{ kind: 'text'; text: string } | { kind: 'image'; url: string } | null>(
		null
	);
	let previewError = $state('');
	let dragDepth = $state(0);
	let uploading = $state(0);

	const files = createQuery(() => ({
		queryKey: queryKeys.files(sandboxId, path),
		queryFn: () => listFiles(sandboxId, path)
	}));

	const entries = $derived(
		[...(files.data?.entries ?? [])].sort((a, b) =>
			a.type === b.type ? a.name.localeCompare(b.name) : a.type === 'dir' ? -1 : 1
		)
	);
	const parent = $derived(parentPath(files.data?.path ?? path));

	$effect.pre(() => {
		const target = reveal;
		if (!target) return;
		untrack(() => {
			path = parentPath(target) ?? workspacePath;
			pending = target;
		});
	});

	$effect(() => {
		const target = pending;
		const listing = files.data;
		if (!target || !listing || files.isFetching || listing.path !== path) return;
		untrack(() => {
			pending = null;
			const entry = listing.entries.find((e) => e.path === target);
			if (entry && entry.type !== 'dir') void select(entry);
		});
	});

	function open(entry: SandboxFile) {
		if (entry.type === 'dir') {
			path = entry.path;
			void select(null);
		} else {
			void select(entry);
		}
	}

	async function select(entry: SandboxFile | null) {
		if (preview?.kind === 'image') URL.revokeObjectURL(preview.url);
		selected = entry;
		preview = null;
		previewError = '';
		if (!entry) return;
		const kind = previewKind(entry.name);
		if (kind === 'none') return;
		if (entry.size > maxPreviewBytes) {
			previewError = t('sandbox.files.tooLarge');
			return;
		}
		try {
			const blob = await readFile(sandboxId, entry.path);
			if (selected?.path !== entry.path) return;
			preview =
				kind === 'image'
					? { kind, url: URL.createObjectURL(blob) }
					: { kind, text: await blob.text() };
		} catch (error) {
			previewError = error instanceof ApiError ? error.title : String(error);
		}
	}

	async function download(entry: SandboxFile) {
		try {
			await downloadFile(sandboxId, entry.path);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		}
	}

	async function upload(list: File[]) {
		if (!list.length) return;
		const dir = files.data?.path ?? path;
		uploading += list.length;
		let uploaded = 0;
		try {
			for (const file of list) {
				try {
					await uploadToSandbox(sandboxId, joinPath(dir, file.name), file);
					uploaded++;
				} catch (error) {
					toast.error(
						t('sandbox.files.uploadFailed', {
							name: file.name,
							error: error instanceof ApiError ? error.title : String(error)
						})
					);
				} finally {
					uploading--;
				}
			}
			if (uploaded) toast.success(t('sandbox.files.uploaded', { count: uploaded }));
		} finally {
			await queryClient.invalidateQueries({ queryKey: queryKeys.files(sandboxId, path) });
		}
	}

	let picker = $state<HTMLInputElement | null>(null);
	const hasFiles = (event: DragEvent) => event.dataTransfer?.types.includes('Files') ?? false;
</script>

<div
	class={cn('relative flex min-h-0 flex-col gap-2', className)}
	data-testid="file-browser"
	role="region"
	aria-label={t('sandbox.files.title')}
	ondragenter={(event) => {
		if (hasFiles(event)) dragDepth++;
	}}
	ondragleave={(event) => {
		if (hasFiles(event)) dragDepth = Math.max(0, dragDepth - 1);
	}}
	ondragover={(event) => {
		if (hasFiles(event)) event.preventDefault();
	}}
	ondrop={(event) => {
		if (!hasFiles(event)) return;
		event.preventDefault();
		dragDepth = 0;
		void upload(Array.from(event.dataTransfer?.files ?? []));
	}}
>
	{#if dragDepth > 0}
		<div
			class="pointer-events-none absolute inset-0 z-10 flex items-center justify-center rounded-md border-2 border-dashed border-primary bg-background/80 text-sm font-medium"
		>
			{t('sandbox.files.drop')}
		</div>
	{/if}
	<div class="flex items-center gap-1">
		<Button
			variant="ghost"
			size="icon"
			disabled={!parent}
			aria-label={t('sandbox.files.up')}
			onclick={() => {
				if (parent) path = parent;
			}}
		>
			<ArrowUp />
		</Button>
		<code class="min-w-0 flex-1 truncate text-xs" data-testid="file-path" title={files.data?.path}>
			{files.data?.path ?? path}
		</code>
		<Button
			variant="ghost"
			size="icon"
			aria-label={t('sandbox.files.refresh')}
			onclick={() => void files.refetch()}
		>
			<RefreshCw class={cn(files.isFetching && 'animate-spin')} />
		</Button>
		<Button
			variant="ghost"
			size="icon"
			aria-label={t('sandbox.files.upload')}
			title={t('sandbox.files.upload')}
			disabled={uploading > 0}
			onclick={() => picker?.click()}
		>
			<Upload />
		</Button>
		<input
			bind:this={picker}
			type="file"
			multiple
			class="hidden"
			aria-label={t('sandbox.files.upload')}
			onchange={(event) => {
				const input = event.currentTarget;
				void upload(Array.from(input.files ?? []));
				input.value = '';
			}}
		/>
	</div>

	{#if files.isError}
		<p role="alert" class="text-sm text-destructive">
			{files.error instanceof ApiError ? files.error.title : files.error?.message}
		</p>
	{:else if files.isPending}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{:else}
		<ul
			class="min-h-0 flex-1 overflow-y-auto rounded-md border"
			aria-label={t('sandbox.files.list')}
		>
			{#each entries as entry (entry.path)}
				<li
					class={cn(
						'flex items-center gap-2 px-2 py-1 text-sm hover:bg-muted',
						selected?.path === entry.path && 'bg-accent text-accent-foreground'
					)}
				>
					<button
						type="button"
						class="flex min-w-0 flex-1 items-center gap-2 text-left"
						onclick={() => open(entry)}
					>
						{#if entry.type === 'dir'}
							<Folder class="size-4 shrink-0 text-primary" />
						{:else}
							<FileIcon class="size-4 shrink-0 text-muted-foreground" />
						{/if}
						<span class="truncate">{entry.name}</span>
					</button>
					{#if entry.type !== 'dir'}
						<span class="text-xs text-muted-foreground">{formatBytes(entry.size)}</span>
						<button
							type="button"
							class="rounded p-1 text-muted-foreground hover:text-foreground"
							aria-label={t('sandbox.files.download', { name: entry.name })}
							onclick={() => void download(entry)}
						>
							<Download class="size-4" />
						</button>
					{/if}
				</li>
			{:else}
				<li class="p-3 text-sm text-muted-foreground">{t('sandbox.files.empty')}</li>
			{/each}
		</ul>
		{#if files.data?.truncated}
			<p class="text-xs text-muted-foreground">{t('sandbox.files.truncated')}</p>
		{/if}
	{/if}

	{#if selected}
		<section
			class="flex max-h-[50%] min-h-24 flex-col gap-1 overflow-hidden rounded-md border"
			aria-label={t('sandbox.files.preview')}
			data-testid="file-preview"
		>
			<div class="flex items-center gap-2 border-b px-2 py-1 text-xs">
				<span class="min-w-0 flex-1 truncate font-mono">{baseName(selected.path)}</span>
				<button type="button" class="underline" onclick={() => void download(selected!)}>
					{t('sandbox.files.downloadShort')}
				</button>
			</div>
			<div class="min-h-0 flex-1 overflow-auto">
				{#if preview?.kind === 'text'}
					<pre class="p-2 font-mono text-xs whitespace-pre-wrap">{preview.text}</pre>
				{:else if preview?.kind === 'image'}
					<img src={preview.url} alt={selected.name} class="max-h-80 object-contain p-2" />
				{:else if previewError}
					<p class="p-2 text-xs text-muted-foreground">{previewError}</p>
				{:else if previewKind(selected.name) === 'none'}
					<p class="p-2 text-xs text-muted-foreground">{t('sandbox.files.noPreview')}</p>
				{:else}
					<p class="p-2 text-xs text-muted-foreground">{t('common.loading')}</p>
				{/if}
			</div>
		</section>
	{/if}
</div>
