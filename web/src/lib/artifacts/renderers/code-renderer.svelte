<script lang="ts">
	import { Download, Play } from '@lucide/svelte';
	import { createQuery } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { downloadArtifact, type ArtifactVersion } from '#lib/api/artifacts.ts';
	import { listPorts, listSandboxes, previewUrl, queryKeys } from '#lib/api/sandboxes.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { t } from '#lib/i18n/t.ts';
	import { entryFile, fileTree } from '../files.ts';
	import CodeView from './code-view.svelte';
	import FileTree from './file-tree.svelte';

	// Code artifacts (spec 14 §7): file tree, Shiki highlighting, "Download zip", and "Run preview" when the agent's
	// sandbox has a listening port (it opens the port preview, which is itself sandboxed, in a new tab).

	let {
		artifactId,
		agentId,
		title,
		version
	}: { artifactId: string; agentId: string; title: string; version: ArtifactVersion } = $props();

	const tree = $derived(fileTree(version.files));
	let picked = $state<string | null>(null);
	const selected = $derived(
		version.files.find((f) => f.path === picked) ?? entryFile(version.files, version.entryPath)
	);

	const sandboxes = createQuery(() => ({
		queryKey: queryKeys.sandboxes(agentId),
		queryFn: () => listSandboxes(agentId)
	}));
	const running = $derived(sandboxes.data?.find((s) => s.status === 'Running') ?? null);
	const ports = createQuery(() => ({
		queryKey: queryKeys.ports(running?.id ?? ''),
		queryFn: () => listPorts(running!.id),
		enabled: !!running
	}));
	const port = $derived(ports.data?.[0]);

	let busy = $state(false);
	async function download() {
		busy = true;
		try {
			await downloadArtifact(artifactId, version.number, `${title}.zip`);
		} catch (error) {
			toast.error(error instanceof ApiError ? error.title : String(error));
		} finally {
			busy = false;
		}
	}
</script>

<div class="@container flex flex-col gap-3" data-testid="artifact-code-renderer">
	<div class="flex flex-wrap items-center gap-2">
		<Button variant="outline" size="sm" disabled={busy} onclick={download}>
			<Download />{t('artifacts.code.downloadZip')}
		</Button>
		{#if port}
			<Button
				variant="outline"
				size="sm"
				href={previewUrl(port)}
				target="_blank"
				rel="noopener noreferrer"
			>
				<Play />{t('artifacts.code.runPreview', { port: port.port })}
			</Button>
		{/if}
		<span class="text-xs text-muted-foreground">
			{t('artifacts.fileCount', { count: version.files.length })}
		</span>
	</div>
	<div class="flex flex-col gap-3 @2xl:flex-row">
		<nav
			class="max-h-48 shrink-0 overflow-auto rounded-md border p-1 @2xl:max-h-[70vh] @2xl:w-56"
			aria-label={t('artifacts.code.files')}
		>
			<FileTree
				nodes={tree}
				selected={selected?.path ?? ''}
				onselect={(path: string) => (picked = path)}
			/>
		</nav>
		<div class="min-w-0 flex-1">
			{#if selected}
				{#key selected.path}
					<p class="mb-1 font-mono text-xs text-muted-foreground">{selected.path}</p>
					<CodeView {artifactId} version={version.number} file={selected} />
				{/key}
			{/if}
		</div>
	</div>
</div>
