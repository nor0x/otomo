<script lang="ts">
	import { onDestroy, onMount } from 'svelte';
	import { MediaQuery } from 'svelte/reactivity';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { ArrowLeft, Eye, Smartphone, Upload } from '@lucide/svelte';
	import {
		getHomeCatalog,
		getHomeData,
		homeQueryKeys,
		type HomeData,
		type ResolvedDesign
	} from '#lib/api/home.ts';
	import {
		localPackKey,
		packQueryKeys,
		previewDesign,
		type PackFileChange,
		type PackIssue
	} from '#lib/api/home-packs.ts';
	import ApprovalDialog from '#lib/components/home-surface/approval-dialog.svelte';
	import ExternalLinkDialog from '#lib/components/home-surface/external-link-dialog.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import { parseGridLayout, roomLayout, type GridLayout } from '#lib/home/design.ts';
	import { serializeGridLayout, type PickableBlock } from '#lib/home/grid-edit.ts';
	import { setupHomeHost } from '#lib/home/home-host.svelte.ts';
	import { PackDraft, textFile } from '#lib/home/pack-draft.svelte.ts';
	import { homePreference } from '#lib/home/preference.svelte.ts';
	import type { TemplateAllowList } from '#lib/home/sanitize.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { cn } from '#lib/utils.ts';
	import CodeEditor from './code-editor.svelte';
	import DesignPreview from './design-preview.svelte';
	import GridEditor from './grid-editor.svelte';
	import PackHistory from './pack-history.svelte';
	import ThemeEditor from './theme-editor.svelte';
	import ValidationPanel from './validation-panel.svelte';

	// The home design editor (spec 26 §6.4) for one design or theme of the local pack: the grid editor, the theme
	// editor, the code editor with the pack's files, its validation panel and a live preview, and the pack's history.
	// All editors work on one draft; "Save" writes it as one new version with a change note.

	type Tab = 'layout' | 'theme' | 'code' | 'history';

	let {
		kind,
		name,
		tab: initialTab = null,
		file: initialFile = null
	}: {
		kind: 'design' | 'theme';
		name: string;
		tab?: Tab | null;
		file?: string | null;
	} = $props();

	const hub = useHub();
	const queryClient = useQueryClient();
	const draft = new PackDraft();

	// svelte-ignore state_referenced_locally
	const itemPath = kind === 'design' ? `designs/${name}.json` : `themes/${name}.json`;
	// svelte-ignore state_referenced_locally
	const ref = `${localPackKey}#${name}`;

	let loadError = $state<string | null>(null);
	let ready = $state(false);
	let sample = $state(false);
	let phone = $state(false);
	let changeNote = $state('');
	// svelte-ignore state_referenced_locally
	let tab = $state<Tab>(initialTab ?? (kind === 'theme' ? 'theme' : 'layout'));
	// svelte-ignore state_referenced_locally
	let openFile = $state<string>(initialFile ?? itemPath);
	// Bumped when the design file changes outside the grid editor, which then starts over from it.
	let gridKey = $state(0);

	const catalog = createQuery(() => ({
		queryKey: homeQueryKeys.catalog,
		queryFn: getHomeCatalog,
		staleTime: Infinity
	}));

	// ---- The draft's items ----

	const itemText = $derived(draft.text(itemPath));
	const item = $derived.by((): Record<string, unknown> | null => {
		if (itemText === undefined) return null;
		try {
			const value = JSON.parse(itemText) as unknown;
			return value && typeof value === 'object' ? (value as Record<string, unknown>) : null;
		} catch {
			return null;
		}
	});
	const layoutKind = $derived(
		(item?.layout as { kind?: string } | undefined)?.kind === 'template' ? 'template' : 'grid'
	);

	/** The local theme the design uses (a bare name or `local/local#name`), if it is in the local pack. */
	const themeName = $derived.by(() => {
		if (kind === 'theme') return name;
		const value = typeof item?.theme === 'string' ? item.theme : null;
		if (!value) return null;
		const local = value.startsWith(`${localPackKey}#`)
			? value.slice(localPackKey.length + 1)
			: value;
		return local.includes('#') || local.includes('/') ? null : local;
	});
	const themePath = $derived(themeName ? `themes/${themeName}.json` : null);
	const themeText = $derived(themePath ? draft.text(themePath) : undefined);

	const gridLayout = $derived.by((): GridLayout | null => {
		if (kind !== 'design' || layoutKind !== 'grid' || !item) return null;
		try {
			return parseGridLayout(item.layout);
		} catch {
			return null;
		}
	});

	// ---- Loading ----

	onMount(() => {
		void (async () => {
			try {
				await draft.load();
				if (!draft.has(itemPath)) {
					loadError = t('homeEditor.notFound', { name });
					return;
				}
				await draft.read(itemPath);
				if (themePath && draft.has(themePath)) await draft.read(themePath);
				const template = (item?.layout as { template?: string } | undefined)?.template;
				if (!initialFile && layoutKind === 'template' && template) openFile = template;
				if (!initialTab && kind === 'design' && layoutKind === 'template') tab = 'code';
				if (draft.has(openFile)) await draft.read(openFile);
				else openFile = itemPath;
				ready = true;
			} catch (error) {
				loadError = error instanceof Error ? error.message : String(error);
			}
		})();
	});

	// ---- Preview and validation ----

	/** A design that shows a theme alone: Room's layout with it (never saved). */
	const themePreviewName = 'otomo-theme-preview';
	const previewName = $derived(kind === 'design' ? name : themePreviewName);
	function previewChanges(): Record<string, PackFileChange> {
		const changes: Record<string, PackFileChange> = $state.snapshot(draft.changes);
		if (kind === 'theme') {
			changes[`designs/${themePreviewName}.json`] = JSON.stringify({
				title: 'Preview',
				theme: name,
				layout: serializeGridLayout(roomLayout)
			});
		}
		return changes;
	}

	let preview = $state<ResolvedDesign | null>(null);
	let previewError = $state<string | null>(null);
	let previewTimer: ReturnType<typeof setTimeout> | undefined;
	let previewCall = 0;
	$effect(() => {
		if (!ready) return;
		void JSON.stringify(draft.changes);
		clearTimeout(previewTimer);
		previewTimer = setTimeout(() => {
			const call = ++previewCall;
			previewDesign(draft.id, previewName, previewChanges()).then(
				(result) => {
					if (call !== previewCall) return;
					preview = result;
					previewError = null;
				},
				(error: unknown) => {
					if (call === previewCall)
						previewError = error instanceof Error ? error.message : String(error);
				}
			);
		}, 300);
	});

	let checking = $state(false);
	let validateTimer: ReturnType<typeof setTimeout> | undefined;
	$effect(() => {
		if (!ready) return;
		void JSON.stringify(draft.changes);
		clearTimeout(validateTimer);
		checking = true;
		validateTimer = setTimeout(() => {
			draft
				.validate()
				.catch(() => {})
				.finally(() => (checking = false));
		}, 600);
	});

	onDestroy(() => {
		clearTimeout(previewTimer);
		clearTimeout(validateTimer);
		host.dispose();
	});

	// ---- The home surface's host: blocks of the preview get live or sample data ----

	function sampleData(scopes: readonly string[]): HomeData {
		const all = (catalog.data?.sampleData ?? {}) as Record<string, unknown>;
		return Object.fromEntries(
			Object.keys(all).map((key) => [key, scopes.includes(key) ? all[key] : null])
		) as unknown as HomeData;
	}

	const host = setupHomeHost({
		hub,
		queryClient,
		design: () => preview,
		guarded: () => true,
		fetcher: (scopes) => (sample ? Promise.resolve(sampleData(scopes)) : getHomeData(scopes))
	});

	function setSample(value: boolean) {
		sample = value;
		void host.homeData.refresh();
	}

	// ---- Editing ----

	function setDesignLayout(layout: GridLayout) {
		if (!item) return;
		draft.set(
			itemPath,
			JSON.stringify({ ...item, layout: serializeGridLayout(layout) }, null, 2) + '\n'
		);
	}

	async function openPath(path: string, line?: number | null, column?: number | null) {
		if (!draft.has(path) || !textFile(path)) return;
		await draft.read(path);
		openFile = path;
		tab = 'code';
		if (line) jump = { line, column: column ?? 1 };
	}

	function openIssue(issue: PackIssue) {
		void openPath(issue.path.split('#')[0], issue.line, issue.column);
	}

	function codeChanged(text: string) {
		draft.set(openFile, text);
		if (openFile === itemPath) gridKey++;
	}

	const assetName = (file: File) => {
		const dot = file.name.lastIndexOf('.');
		const base = (dot > 0 ? file.name.slice(0, dot) : file.name)
			.toLowerCase()
			.replace(/[^a-z0-9-]+/g, '-')
			.replace(/^-+|-+$/g, '')
			.slice(0, 40);
		const extension = dot > 0 ? file.name.slice(dot).toLowerCase() : '';
		return `assets/${base || 'file'}${extension}`;
	};

	async function upload(file: File): Promise<string> {
		const path = assetName(file);
		const bytes = new Uint8Array(await file.arrayBuffer());
		let binary = '';
		for (let i = 0; i < bytes.length; i += 0x8000) {
			binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
		}
		draft.upload(path, btoa(binary));
		return path;
	}

	async function uploadFromInput(event: Event & { currentTarget: HTMLInputElement }) {
		const file = event.currentTarget.files?.[0];
		event.currentTarget.value = '';
		if (file) toast.success(t('homeEditor.code.uploaded', { path: await upload(file) }));
	}

	// Where the code editor moves the cursor next (from the validation panel).
	let jump = $state<{ line: number; column: number } | null>(null);

	// ---- Saving ----

	async function save() {
		try {
			const version = await draft.save(changeNote.trim() || null);
			changeNote = '';
			toast.success(t('homeEditor.saved', { version }));
			await queryClient.invalidateQueries({ queryKey: ['home', 'design'] });
			await queryClient.invalidateQueries({ queryKey: packQueryKeys.all });
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
			void draft.validate().catch(() => {});
		}
	}

	function discard() {
		draft.discard();
		gridKey++;
	}

	async function restored() {
		draft.discard();
		await draft.refresh();
		await draft.read(itemPath);
		if (themePath && draft.has(themePath)) await draft.read(themePath);
		if (draft.has(openFile)) await draft.read(openFile);
		gridKey++;
	}

	async function use() {
		try {
			await homePreference.setDesign(ref);
			toast.success(t('homeEditor.used'));
		} catch (error) {
			toast.error(error instanceof Error ? error.message : String(error));
		}
	}

	const tabs = $derived(
		[
			kind === 'design' && layoutKind === 'grid' ? 'layout' : null,
			themePath && draft.has(themePath) ? 'theme' : null,
			'code',
			'history'
		].filter((value): value is Tab => value !== null)
	);

	const blocks = $derived<PickableBlock[]>([
		...(catalog.data?.blocks ?? []).map((b) => ({
			type: b.name,
			title: b.title,
			description: b.description,
			data: b.data
		})),
		...(draft.pack?.items ?? [])
			.filter((i) => i.kind === 'block')
			.map((i) => ({ type: `script:${i.name}`, title: i.title, description: '', data: [] }))
	]);
	const schemas = $derived(
		Object.fromEntries((catalog.data?.blocks ?? []).map((b) => [b.name, b.options]))
	);

	const assets = $derived(draft.paths.filter((p) => p.startsWith('assets/')));
	const textPaths = $derived(draft.paths.filter(textFile));
	const allowList = $derived((catalog.data?.allowList ?? null) as TemplateAllowList | null);
	const wide = new MediaQuery('min-width: 1100px');
	const title = $derived(typeof item?.title === 'string' && item.title ? item.title : name);
</script>

<div class="flex h-full min-h-0 flex-col" data-testid="home-editor" data-ready={ready}>
	<header class="flex flex-wrap items-center gap-2 border-b px-4 py-2 lg:pr-14">
		<Button
			size="icon"
			variant="ghost"
			href="/settings/home"
			aria-label={t('homeEditor.back')}
			title={t('homeEditor.back')}
		>
			<ArrowLeft />
		</Button>
		<h1 class="min-w-0 truncate text-base font-semibold">
			{t(kind === 'design' ? 'homeEditor.titleDesign' : 'homeEditor.titleTheme', { title })}
		</h1>
		{#if draft.dirty}
			<span class="text-xs text-muted-foreground" data-testid="home-editor-dirty">
				{t('homeEditor.unsaved')}
			</span>
		{/if}
		<div class="ml-auto flex flex-wrap items-center gap-2">
			<label class="flex items-center gap-1.5 text-xs">
				<input
					type="checkbox"
					checked={sample}
					onchange={(e) => setSample(e.currentTarget.checked)}
				/>
				{t('homeEditor.sampleData')}
			</label>
			<Button
				size="sm"
				variant={phone ? 'secondary' : 'ghost'}
				aria-pressed={phone}
				onclick={() => (phone = !phone)}
				data-testid="home-editor-phone"
			>
				<Smartphone />{t('homeEditor.phone')}
			</Button>
			{#if kind === 'design'}
				<Button size="sm" variant="ghost" href={`/?preview=${encodeURIComponent(ref)}`}>
					<Eye />{t('homeEditor.view')}
				</Button>
				<Button
					size="sm"
					variant="outline"
					onclick={use}
					disabled={draft.dirty}
					data-testid="home-editor-use"
				>
					{t('homeEditor.use')}
				</Button>
			{/if}
			<Input
				class="h-8 w-56"
				placeholder={t('homeEditor.changeNote')}
				aria-label={t('homeEditor.changeNote')}
				maxlength={500}
				bind:value={changeNote}
				data-testid="home-editor-note"
			/>
			<Button size="sm" variant="ghost" onclick={discard} disabled={!draft.dirty || draft.saving}>
				{t('homeEditor.discard')}
			</Button>
			<Button
				size="sm"
				onclick={save}
				disabled={!draft.dirty || draft.saving}
				data-testid="home-editor-save"
			>
				{t('common.save')}
			</Button>
		</div>
	</header>

	{#if loadError}
		<p class="p-6 text-sm text-destructive" role="alert">{loadError}</p>
	{:else if !ready || !catalog.data}
		<p class="p-6 text-sm text-muted-foreground" aria-busy="true">{t('common.loading')}</p>
	{:else}
		<div class="flex gap-1 border-b px-4" role="tablist" aria-label={t('homeEditor.tabs')}>
			{#each tabs as value (value)}
				<button
					type="button"
					role="tab"
					aria-selected={tab === value}
					aria-controls="home-editor-panel"
					class={cn(
						'-mb-px border-b-2 px-3 py-2 text-sm',
						tab === value
							? 'border-primary font-medium'
							: 'border-transparent text-muted-foreground hover:text-foreground'
					)}
					onclick={() => (tab = value)}
					data-testid={`home-editor-tab-${value}`}
				>
					{t(`homeEditor.tab.${value}` as MessageKey)}
				</button>
			{/each}
		</div>

		<div id="home-editor-panel" role="tabpanel" class="flex min-h-0 flex-1 flex-col">
			{#if tab === 'layout' && gridLayout}
				{#key gridKey}
					<GridEditor
						layout={gridLayout}
						theme={preview?.theme}
						css={preview?.css ?? ''}
						{phone}
						{blocks}
						{schemas}
						onchange={setDesignLayout}
					/>
				{/key}
			{:else if tab === 'layout'}
				<p class="p-4 text-sm text-destructive" role="alert">{t('homeEditor.grid.invalid')}</p>
			{:else if tab === 'theme' && themePath && themeText !== undefined}
				<div class={cn('flex min-h-0 flex-1', wide.current ? 'flex-row' : 'flex-col')}>
					<div class={cn('min-h-0 overflow-y-auto', wide.current && 'w-1/2')}>
						<ThemeEditor
							text={themeText}
							catalog={catalog.data}
							{assets}
							onchange={(text: string) => draft.set(themePath, text)}
							onupload={upload}
						/>
					</div>
					<div class="min-h-0 flex-1 overflow-auto bg-muted/40 p-4">
						{@render previewPane()}
					</div>
				</div>
			{:else if tab === 'code'}
				<div class={cn('flex min-h-0 flex-1', wide.current ? 'flex-row' : 'flex-col')}>
					<nav
						class="flex shrink-0 flex-col gap-0.5 overflow-y-auto border-r p-2 text-sm"
						class:w-56={wide.current}
						aria-label={t('homeEditor.code.files')}
						data-testid="home-file-tree"
					>
						{#each textPaths as path (path)}
							<button
								type="button"
								class={cn(
									'truncate rounded px-2 py-1 text-left font-mono text-xs hover:bg-muted',
									path === openFile && 'bg-accent text-accent-foreground'
								)}
								aria-current={path === openFile ? 'true' : undefined}
								onclick={() => openPath(path)}
							>
								{path}{path in draft.changes ? ' •' : ''}
							</button>
						{/each}
						<label class="mt-2 flex cursor-pointer items-center gap-1.5 px-2 text-xs">
							<Upload class="size-3.5" aria-hidden="true" />
							{t('homeEditor.code.upload')}
							<input type="file" class="sr-only" onchange={uploadFromInput} />
						</label>
					</nav>
					<div class="flex min-h-[20rem] min-w-0 flex-1 flex-col">
						<div class="flex min-h-0 flex-1 flex-col p-2">
							<CodeEditor
								{jump}
								path={openFile}
								value={draft.text(openFile) ?? ''}
								label={t('homeEditor.code.label', { path: openFile })}
								onchange={codeChanged}
							/>
						</div>
						<ValidationPanel validation={draft.validation} {checking} onopen={openIssue} />
					</div>
					<div class={cn('min-h-0 overflow-auto bg-muted/40 p-4', wide.current && 'w-[45%]')}>
						{@render previewPane()}
					</div>
				</div>
			{:else if tab === 'history' && draft.pack}
				<div class="min-h-0 overflow-y-auto">
					<PackHistory
						packId={draft.pack.id}
						current={draft.pack.currentVersion}
						design={kind === 'design' ? ref : undefined}
						dirty={draft.dirty}
						onrestored={restored}
					/>
				</div>
			{/if}
		</div>
		{#if tab !== 'code'}
			<ValidationPanel validation={draft.validation} {checking} onopen={openIssue} />
		{/if}
	{/if}
</div>

{#snippet previewPane()}
	{#if previewError}
		<p class="text-sm text-destructive" role="alert" data-testid="home-editor-preview-error">
			{t('homeEditor.preview.error', { reason: previewError })}
		</p>
	{:else if preview}
		<DesignPreview
			design={preview}
			{allowList}
			{phone}
			onexternal={(url: string) => (host.externalUrl = url)}
		/>
	{:else}
		<p class="text-sm text-muted-foreground" aria-busy="true">{t('common.loading')}</p>
	{/if}
{/snippet}

<ApprovalDialog
	bind:request={
		() => host.approval?.request ?? null, (value) => (!value ? (host.approval = null) : undefined)
	}
	agentName={host.approval?.agentName ?? ''}
/>
<ExternalLinkDialog bind:url={host.externalUrl} />
