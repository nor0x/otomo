<script lang="ts">
	import {
		Archive,
		ArchiveRestore,
		BookPlus,
		Download,
		ExternalLink,
		MoreHorizontal,
		Pin,
		PinOff,
		Trash2
	} from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import {
		archiveArtifact,
		artifactPageUrl,
		artifactQueryKeys,
		deleteArtifact,
		downloadArtifact,
		formatBytes,
		getArtifact,
		getArtifactVersion,
		updateArtifact
	} from '#lib/api/artifacts.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import ArtifactRenderer from '#lib/artifacts/renderers/artifact-renderer.svelte';
	import { kindIcons } from '#lib/artifacts/kinds.ts';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Dialog from '#lib/components/ui/dialog.svelte';
	import Menu, { type MenuItem } from '#lib/components/ui/menu.svelte';
	import { ago } from '#lib/i18n/format.ts';
	import { t } from '#lib/i18n/t.ts';
	import AddToKnowledgeDialog from './add-to-knowledge-dialog.svelte';

	// One artifact (spec 14 §7): the renderer of a version, a version switcher, download, pin, "Add to knowledge
	// base", "Open in new tab" (in the side panel), archive and delete.

	let {
		artifactId,
		version: requested,
		versionId,
		compact = false,
		onversion,
		ondeleted
	}: {
		artifactId: string;
		/** The version number to show; the current version when neither it nor `versionId` is set. */
		version?: number;
		versionId?: string;
		/** The side panel's layout. */
		compact?: boolean;
		onversion?: (number: number) => void;
		ondeleted?: () => void;
	} = $props();

	const queryClient = useQueryClient();
	const detail = createQuery(() => ({
		queryKey: artifactQueryKeys.detail(artifactId),
		queryFn: () => getArtifact(artifactId)
	}));

	let picked = $state<number | null>(null);
	const number = $derived.by(() => {
		const data = detail.data;
		if (!data) return null;
		if (picked !== null) return picked;
		if (requested && data.versions.some((v) => v.number === requested)) return requested;
		const byId = versionId ? data.versions.find((v) => v.id === versionId) : undefined;
		return byId?.number ?? data.currentVersion?.number ?? null;
	});
	const version = createQuery(() => ({
		queryKey: artifactQueryKeys.version(artifactId, number ?? 0),
		queryFn: () => getArtifactVersion(artifactId, number!),
		enabled: number !== null
	}));
	const summary = $derived(detail.data?.versions.find((v) => v.number === number));

	let busy = $state(false);
	let knowledgeOpen = $state(false);
	let deleteOpen = $state(false);

	function choose(value: number) {
		picked = value;
		onversion?.(value);
	}

	async function act(action: () => Promise<unknown>, done?: string): Promise<boolean> {
		busy = true;
		try {
			await action();
			if (done) toast.success(done);
			return true;
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
			return false;
		} finally {
			busy = false;
		}
	}

	async function refresh() {
		await queryClient.invalidateQueries({
			queryKey: artifactQueryKeys.detail(artifactId),
			exact: true
		});
		await queryClient.invalidateQueries({ queryKey: ['artifacts', 'list'] });
	}

	async function togglePin() {
		const pinned = !detail.data?.pinned;
		if (await act(() => updateArtifact(artifactId, { pinned }))) await refresh();
	}

	async function setArchived(archived: boolean) {
		const done = archived ? t('artifacts.archived') : t('artifacts.unarchived');
		if (await act(() => archiveArtifact(artifactId, archived), done)) await refresh();
	}

	async function remove() {
		if (await act(() => deleteArtifact(artifactId), t('artifacts.deleted'))) {
			deleteOpen = false;
			queryClient.removeQueries({ queryKey: artifactQueryKeys.detail(artifactId) });
			await queryClient.invalidateQueries({ queryKey: ['artifacts', 'list'] });
			ondeleted?.();
		}
	}

	function download() {
		const data = detail.data;
		if (!data || number === null) return;
		void act(() => downloadArtifact(artifactId, number, data.title));
	}

	const items = $derived.by((): MenuItem[] => {
		const data = detail.data;
		if (!data) return [];
		return data.archived
			? [
					{
						label: t('artifacts.unarchive'),
						icon: ArchiveRestore,
						onselect: () => setArchived(false)
					},
					{
						label: t('artifacts.delete'),
						icon: Trash2,
						destructive: true,
						onselect: () => (deleteOpen = true)
					}
				]
			: [{ label: t('artifacts.archive'), icon: Archive, onselect: () => setArchived(true) }];
	});
</script>

{#if detail.isError}
	<p role="alert" class="text-sm text-destructive">{detail.error?.message}</p>
{:else if detail.data}
	{@const artifact = detail.data}
	{@const Icon = kindIcons[artifact.kind]}
	<article class="flex min-h-0 flex-col gap-3" data-testid="artifact-viewer" data-id={artifact.id}>
		<header class="flex flex-col gap-2">
			<div class="flex items-start gap-2">
				<Icon class="mt-1 size-4 shrink-0 text-muted-foreground" />
				<h2
					class={compact
						? 'min-w-0 flex-1 text-base font-semibold break-words'
						: 'min-w-0 flex-1 text-xl font-semibold break-words'}
				>
					{artifact.title}
				</h2>
				{#if artifact.archived}<Badge>{t('artifacts.archivedBadge')}</Badge>{/if}
			</div>
			<div class="flex flex-wrap items-center gap-1">
				{#if artifact.versions.length > 1}
					<select
						class="h-8 rounded-md border border-input bg-surface px-2 text-xs shadow-xs"
						aria-label={t('artifacts.version.label')}
						value={number}
						onchange={(e) => choose(Number(e.currentTarget.value))}
					>
						{#each [...artifact.versions].reverse() as v (v.id)}
							<option value={v.number}>
								{t('artifacts.version.option', { number: v.number })}
							</option>
						{/each}
					</select>
				{:else if number !== null}
					<span class="px-1 text-xs text-muted-foreground">
						{t('artifacts.version.option', { number })}
					</span>
				{/if}
				<Button
					variant="ghost"
					size="icon"
					aria-label={t('artifacts.download')}
					title={t('artifacts.download')}
					disabled={busy || number === null}
					onclick={download}
				>
					<Download />
				</Button>
				<Button
					variant="ghost"
					size="icon"
					aria-label={artifact.pinned ? t('artifacts.unpin') : t('artifacts.pin')}
					aria-pressed={artifact.pinned}
					title={artifact.pinned ? t('artifacts.unpin') : t('artifacts.pin')}
					disabled={busy}
					onclick={togglePin}
				>
					{#if artifact.pinned}<PinOff />{:else}<Pin />{/if}
				</Button>
				<Button
					variant="ghost"
					size="icon"
					aria-label={t('artifacts.toKnowledge.open')}
					title={t('artifacts.toKnowledge.open')}
					disabled={!version.data}
					onclick={() => (knowledgeOpen = true)}
				>
					<BookPlus />
				</Button>
				{#if compact}
					<Button
						variant="ghost"
						size="icon"
						href={artifactPageUrl(artifact.id, number ?? undefined)}
						target="_blank"
						rel="noopener"
						aria-label={t('artifacts.openInNewTab')}
						title={t('artifacts.openInNewTab')}
					>
						<ExternalLink />
					</Button>
				{/if}
				<Menu {items} align="end">
					{#snippet trigger({ props })}
						<Button {...props} variant="ghost" size="icon" aria-label={t('artifacts.more')}>
							<MoreHorizontal />
						</Button>
					{/snippet}
				</Menu>
			</div>
			{#if summary}
				<p class="flex flex-wrap items-center gap-x-2 text-xs text-muted-foreground">
					<span>{t(`artifacts.kind.${artifact.kind}`)}</span>
					<span>{t('artifacts.fileCount', { count: summary.fileCount })}</span>
					<span>{formatBytes(summary.sizeBytes)}</span>
					<span>{ago(summary.createdAt)}</span>
					{#if summary.autoPublished}<Badge>{t('artifacts.autoPublished')}</Badge>{/if}
				</p>
			{/if}
			{#if version.data?.description}
				<p class="text-sm text-muted-foreground">{version.data.description}</p>
			{/if}
			{#if version.data?.skippedEntries}
				<p class="text-xs text-muted-foreground">
					{t('artifacts.skipped', { count: version.data.skippedEntries })}
				</p>
			{/if}
		</header>
		{#if version.isError}
			<p role="alert" class="text-sm text-destructive">{version.error?.message}</p>
		{:else if version.data}
			{#key `${artifact.id}:${version.data.number}`}
				<ArtifactRenderer {artifact} version={version.data} />
			{/key}
			<AddToKnowledgeDialog
				bind:open={knowledgeOpen}
				artifactId={artifact.id}
				version={version.data}
			/>
		{:else if number === null}
			<p class="text-sm text-muted-foreground">{t('artifacts.empty')}</p>
		{:else}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{/if}
	</article>

	<Dialog bind:open={deleteOpen} title={t('artifacts.deleteTitle')}>
		<div class="flex flex-col gap-4 p-5">
			<h2 class="text-base font-semibold">{t('artifacts.deleteTitle')}</h2>
			<p class="text-sm">{t('artifacts.deleteBody', { title: artifact.title })}</p>
			<div class="flex justify-end gap-2">
				<Button variant="ghost" onclick={() => (deleteOpen = false)}>{t('common.cancel')}</Button>
				<Button variant="destructive" disabled={busy} onclick={remove}>
					{t('artifacts.delete')}
				</Button>
			</div>
		</div>
	</Dialog>
{:else}
	<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
{/if}
