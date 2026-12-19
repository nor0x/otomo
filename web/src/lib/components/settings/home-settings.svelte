<script lang="ts">
	import { goto } from '$app/navigation';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import { Download, Eye, Maximize, Pencil, Plus, RefreshCw, Trash2 } from '@lucide/svelte';
	import { getConnection } from '#lib/api/client.ts';
	import {
		checkPackUpdate,
		cloneDesign,
		deletePack,
		exportPack,
		galleryQueryKeys,
		getGallery,
		getPack,
		listPacks,
		localPackKey,
		packQueryKeys,
		splitRef,
		writePackFiles,
		type Pack,
		type PackFileChange,
		type PackOrigin,
		type PackItem
	} from '#lib/api/home-packs.ts';
	import PackHistory from '#lib/components/home-editor/pack-history.svelte';
	import HomePackExport from './home-pack-export.svelte';
	import HomeGallery from './home-gallery.svelte';
	import HomePackImport from './home-pack-import.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import Menu from '#lib/components/ui/menu.svelte';
	import { loadAssets, revokeAssets } from '#lib/home/assets.ts';
	import { defaultDesign } from '#lib/home/design.ts';
	import { kiosk } from '#lib/home/kiosk.svelte.ts';
	import { homePreference } from '#lib/home/preference.svelte.ts';
	import { formatDateTime } from '#lib/i18n/format.ts';
	import { t, type MessageKey } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';

	// Settings → Home (spec 26 §6.4, §6.9): the designs of every pack with Use, Preview and Customize (a local copy
	// opened in the editor), the themes, and the packs with their history, export, updates and uninstall, and import.

	type Tab = 'designs' | 'themes' | 'packs' | 'gallery';
	let tab = $state<Tab>('designs');

	const queryClient = useQueryClient();
	const packs = createQuery(() => ({
		queryKey: packQueryKeys.list,
		queryFn: async () => {
			const summaries = await listPacks();
			return Promise.all(summaries.map((s) => getPack(s.id).then((r) => r.pack)));
		}
	}));

	const designs = $derived(
		(packs.data ?? []).flatMap((pack) =>
			pack.items.filter((i) => i.kind === 'design').map((item) => ({ pack, item }))
		)
	);
	const themes = $derived(
		(packs.data ?? []).flatMap((pack) =>
			pack.items.filter((i) => i.kind === 'theme').map((item) => ({ pack, item }))
		)
	);
	const local = $derived((packs.data ?? []).find((p) => p.key === localPackKey) ?? null);

	const chosen = $derived(homePreference.value.designId ?? defaultDesign);
	const phoneChosen = $derived(homePreference.value.phoneDesignId);

	// Preview images: object URLs in the native apps, which cannot send the session cookie.
	let previews = $state<ReadonlyMap<string, string>>(new Map());
	$effect(() => {
		const paths = designs.map((d) => d.item.previewUrl).filter((p): p is string => !!p);
		let current: Map<string, string> | null = null;
		let cancelled = false;
		void loadAssets(paths, getConnection()).then((urls) => {
			if (cancelled) return revokeAssets(urls);
			current = urls;
			previews = urls;
		});
		return () => {
			cancelled = true;
			if (current) revokeAssets(current);
		};
	});

	function report(error: unknown) {
		toast.error(error instanceof Error ? error.message : String(error));
	}

	async function use(ref: string, phone: boolean) {
		try {
			if (phone) await homePreference.setPhoneDesign(ref === defaultDesign ? null : ref);
			else await homePreference.setDesign(ref === defaultDesign ? null : ref);
			toast.success(t('settings.saved'), { id: 'home-saved' });
		} catch (error) {
			report(error);
		}
	}

	let busy = $state<string | null>(null);
	async function customize(item: PackItem, pack: Pack) {
		busy = item.ref;
		try {
			const ref = pack.key === localPackKey ? item.ref : await cloneDesign(item.ref);
			await queryClient.invalidateQueries({ queryKey: packQueryKeys.all });
			await goto(`/home/edit?design=${encodeURIComponent(splitRef(ref).name)}`);
		} catch (error) {
			report(error);
		} finally {
			busy = null;
		}
	}

	/** Writes files of the local pack (deleting with null) and refreshes the list. */
	async function writeLocal(files: Record<string, PackFileChange>, note: string) {
		if (!local) return;
		const { etag } = await getPack(local.id);
		await writePackFiles(local.id, files, note, etag);
		await queryClient.invalidateQueries({ queryKey: packQueryKeys.all });
		await queryClient.invalidateQueries({ queryKey: ['home', 'design'] });
	}

	// The ref, not the item: state wraps an object in a proxy, which never equals the list's item.
	let deleting = $state<string | null>(null);
	async function deleteDesign(item: PackItem) {
		if (!local) return;
		busy = item.ref;
		try {
			// The design and the files only it names by its name: template, CSS and preview.
			const name = item.name;
			const own = local.files
				.map((f) => f.path)
				.filter(
					(p) =>
						p === item.file ||
						p === `designs/${name}.liquid` ||
						p === `designs/${name}.css` ||
						p.startsWith(`previews/${name}.`)
				);
			await writeLocal(
				Object.fromEntries(own.map((p) => [p, null])),
				t('settings.home.deletedNote', { name: item.title })
			);
			if (homePreference.value.designId === item.ref) await homePreference.setDesign(null);
			if (homePreference.value.phoneDesignId === item.ref)
				await homePreference.setPhoneDesign(null);
			toast.success(t('settings.home.deleted', { name: item.title }));
		} catch (error) {
			report(error);
		} finally {
			busy = null;
			deleting = null;
		}
	}

	let newTheme = $state('');
	const themeName = $derived(
		newTheme
			.trim()
			.toLowerCase()
			.replace(/[^a-z0-9-]+/g, '-')
			.replace(/^-+|-+$/g, '')
			.slice(0, 40)
	);
	async function createTheme(event: SubmitEvent) {
		event.preventDefault();
		if (!themeName || !local) return;
		if (local.files.some((f) => f.path === `themes/${themeName}.json`)) {
			toast.error(t('settings.home.themeTaken', { name: themeName }));
			return;
		}
		try {
			const theme = { title: newTheme.trim(), scheme: 'both', tokens: {} };
			await writeLocal(
				{ [`themes/${themeName}.json`]: JSON.stringify(theme, null, 2) + '\n' },
				t('settings.home.themeCreatedNote', { name: newTheme.trim() })
			);
			await goto(`/home/edit?theme=${themeName}`);
		} catch (error) {
			report(error);
		}
	}

	async function openAsDisplay() {
		await kiosk.fullscreen();
		await goto('/?kiosk');
	}

	const kindLabel: Record<string, MessageKey> = {
		BuiltIn: 'settings.home.kind.builtIn',
		Local: 'settings.home.kind.local',
		Installed: 'settings.home.kind.installed'
	};
	let historyOf = $state<string | null>(null);
	// The Gallery tab only when the server has gallery indexes (spec 26 §5.2).
	const gallery = createQuery(() => ({
		queryKey: galleryQueryKeys.first,
		queryFn: () => getGallery({})
	}));
	const tabs = $derived<Tab[]>(
		(gallery.data?.indexes.length ?? 0) > 0
			? ['designs', 'themes', 'packs', 'gallery']
			: ['designs', 'themes', 'packs']
	);

	// Sharing (spec 26 §6.9)
	let importRequest = $state<PackOrigin | null>(null);
	let exporting = $state(false);
	let packBusy = $state<string | null>(null);
	let uninstalling = $state<string | null>(null);
	let latest = $state<Record<string, string>>({});

	async function exportOne(pack: Pack) {
		if (pack.key === localPackKey) {
			exporting = true;
			return;
		}
		packBusy = pack.id;
		try {
			await exportPack(pack.id);
		} catch (error) {
			report(error);
		} finally {
			packBusy = null;
		}
	}

	async function checkUpdates(pack: Pack) {
		packBusy = pack.id;
		try {
			const update = await checkPackUpdate(pack.id);
			if (update.updateAvailable && update.latest) {
				latest = { ...latest, [pack.id]: update.latest };
			} else {
				toast.success(
					t('settings.home.share.upToDate', { title: pack.title, version: pack.version })
				);
			}
			await queryClient.invalidateQueries({ queryKey: packQueryKeys.all });
		} catch (error) {
			report(error);
		} finally {
			packBusy = null;
		}
	}

	async function uninstall(pack: Pack) {
		packBusy = pack.id;
		try {
			await deletePack(pack.id);
			await queryClient.invalidateQueries({ queryKey: packQueryKeys.all });
			await queryClient.invalidateQueries({ queryKey: ['home', 'design'] });
			toast.success(t('settings.home.share.uninstalled', { title: pack.title }));
		} catch (error) {
			report(error);
		} finally {
			packBusy = null;
			uninstalling = null;
		}
	}
</script>

<Card class="flex flex-col gap-4 p-5" data-testid="home-settings">
	<div class="flex flex-wrap items-start justify-between gap-3">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('settings.home')}</h2>
			<p class="text-sm text-muted-foreground">{t('settings.home.body')}</p>
		</div>
		<Button size="sm" variant="outline" onclick={openAsDisplay} data-testid="home-open-display">
			<Maximize />{t('settings.home.display')}
		</Button>
	</div>

	<div class="flex gap-1 border-b" role="tablist" aria-label={t('settings.home')}>
		{#each tabs as value (value)}
			<button
				type="button"
				role="tab"
				aria-selected={tab === value}
				aria-controls="home-settings-panel"
				class={cn(
					'-mb-px border-b-2 px-3 py-2 text-sm',
					tab === value
						? 'border-primary font-medium'
						: 'border-transparent text-muted-foreground hover:text-foreground'
				)}
				onclick={() => (tab = value)}
				data-testid={`home-settings-tab-${value}`}
			>
				{t(`settings.home.tab.${value}`)}
			</button>
		{/each}
	</div>

	<div id="home-settings-panel" role="tabpanel">
		{#if packs.isPending}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{:else if packs.isError}
			<p class="text-sm text-destructive" role="alert">{packs.error.message}</p>
		{:else if tab === 'gallery'}
			<HomeGallery />
		{:else if tab === 'designs'}
			<ul class="grid gap-3 sm:grid-cols-2 lg:grid-cols-3" data-testid="home-designs">
				{#each designs as { pack, item } (item.ref)}
					{@const preview = item.previewUrl ? previews.get(item.previewUrl) : undefined}
					<li
						class="flex flex-col overflow-hidden rounded-lg border"
						data-testid="home-design-card"
						data-ref={item.ref}
					>
						<div class="flex aspect-video items-center justify-center bg-muted">
							{#if preview}
								<img src={preview} alt="" class="h-full w-full object-cover" />
							{:else}
								<span class="text-xs text-muted-foreground">{item.title}</span>
							{/if}
						</div>
						<div class="flex flex-1 flex-col gap-2 p-3">
							<div class="flex flex-col">
								<span class="flex flex-wrap items-center gap-2 text-sm font-medium">
									{item.title}
									{#if chosen === item.ref}
										<span class="rounded bg-primary px-1.5 text-[11px] text-primary-foreground">
											{t('settings.home.inUse')}
										</span>
									{/if}
									{#if phoneChosen === item.ref}
										<span class="rounded bg-muted px-1.5 text-[11px]">
											{t('settings.home.onPhones')}
										</span>
									{/if}
								</span>
								<span class="text-xs text-muted-foreground">
									{pack.title} · {pack.author}
								</span>
							</div>
							<div class="mt-auto flex flex-wrap gap-1.5">
								<Menu
									align="start"
									items={[
										{
											label: t('settings.home.useEverywhere'),
											onselect: () => void use(item.ref, false)
										},
										{
											label: t('settings.home.usePhones'),
											onselect: () => void use(item.ref, true)
										}
									]}
								>
									{#snippet trigger({ props })}
										<Button {...props} size="sm" data-testid="home-design-use">
											{t('settings.home.use')}
										</Button>
									{/snippet}
								</Menu>
								<Button
									size="sm"
									variant="ghost"
									href={`/?preview=${encodeURIComponent(item.ref)}`}
									aria-label={t('settings.home.previewOf', { name: item.title })}
								>
									<Eye />{t('settings.home.preview')}
								</Button>
								<Button
									size="sm"
									variant="outline"
									disabled={busy === item.ref}
									onclick={() => customize(item, pack)}
									data-testid="home-design-customize"
								>
									<Pencil />{pack.key === localPackKey
										? t('settings.home.edit')
										: t('settings.home.customize')}
								</Button>
								{#if pack.key === localPackKey}
									<Button
										size="icon"
										variant="ghost"
										class="size-8"
										aria-label={t('settings.home.delete', { name: item.title })}
										onclick={() => (deleting = item.ref)}
										disabled={busy === item.ref}
										data-testid="home-design-delete"
									>
										<Trash2 />
									</Button>
								{/if}
							</div>
							{#if deleting === item.ref}
								<div class="flex flex-wrap items-center gap-2 text-xs" role="alert">
									{t('settings.home.deleteConfirm', { name: item.title })}
									<Button size="sm" variant="destructive" onclick={() => deleteDesign(item)}>
										{t('settings.home.deleteYes')}
									</Button>
									<Button size="sm" variant="ghost" onclick={() => (deleting = null)}>
										{t('common.cancel')}
									</Button>
								</div>
							{/if}
						</div>
					</li>
				{/each}
			</ul>
		{:else if tab === 'themes'}
			<div class="flex flex-col gap-3">
				<ul class="flex flex-col divide-y rounded-md border" data-testid="home-themes">
					{#each themes as { pack, item } (item.ref)}
						<li class="flex flex-wrap items-center gap-3 px-3 py-2 text-sm" data-ref={item.ref}>
							<span class="flex min-w-0 flex-1 flex-col">
								<span class="font-medium">{item.title}</span>
								<span class="font-mono text-xs text-muted-foreground">{item.ref}</span>
							</span>
							{#if pack.key === localPackKey}
								<Button size="sm" variant="outline" href={`/home/edit?theme=${item.name}`}>
									<Pencil />{t('settings.home.edit')}
								</Button>
							{/if}
						</li>
					{/each}
				</ul>
				<form class="flex flex-wrap items-end gap-2" onsubmit={createTheme}>
					<div class="flex flex-col gap-1.5">
						<Label for="home-new-theme">{t('settings.home.newTheme')}</Label>
						<Input id="home-new-theme" bind:value={newTheme} maxlength={100} />
					</div>
					<Button type="submit" size="sm" disabled={!themeName} data-testid="home-new-theme">
						<Plus />{t('settings.home.createTheme')}
					</Button>
				</form>
			</div>
		{:else}
			<ul class="flex flex-col gap-2" data-testid="home-packs">
				{#each packs.data as pack (pack.id)}
					<li class="flex flex-col rounded-md border" data-key={pack.key}>
						<div class="flex flex-wrap items-center gap-3 px-3 py-2 text-sm">
							<span class="flex min-w-0 flex-1 flex-col">
								<span class="font-medium">{pack.title}</span>
								<span class="text-xs text-muted-foreground">
									{t(kindLabel[pack.kind])} · {pack.key} · {pack.version} ·
									{t('settings.home.versionOf', { number: pack.currentVersion })}
									{#if pack.updatedAt}· {formatDateTime(pack.updatedAt)}{/if}
								</span>
							</span>
							{#if pack.updateAvailable || latest[pack.id]}
								<span class="rounded bg-primary px-1.5 text-[11px] text-primary-foreground">
									{t('settings.home.share.updateAvailable')}
								</span>
							{/if}
							<div class="flex flex-wrap gap-1">
								{#if pack.kind === 'Installed' && pack.source?.url}
									{@const sourceUrl = pack.source.url}
									{#if pack.updateAvailable || latest[pack.id]}
										<Button
											size="sm"
											onclick={() =>
												(importRequest =
													pack.source?.kind === 'gallery' && pack.source.indexUrl
														? { gallery: { indexUrl: pack.source.indexUrl, key: pack.key } }
														: { url: sourceUrl })}
											data-testid="home-pack-update"
										>
											{latest[pack.id]
												? t('settings.home.share.updateTo', { version: latest[pack.id] })
												: t('settings.home.share.update')}
										</Button>
									{:else}
										<Button
											size="sm"
											variant="ghost"
											disabled={packBusy === pack.id}
											onclick={() => checkUpdates(pack)}
											data-testid="home-pack-check-updates"
										>
											<RefreshCw />{t('settings.home.share.checkUpdates')}
										</Button>
									{/if}
								{/if}
								{#if pack.kind !== 'Local' || pack.items.length > 0}
									<Button
										size="sm"
										variant="ghost"
										disabled={packBusy === pack.id}
										aria-label={t('settings.home.share.exportOf', { name: pack.title })}
										onclick={() => exportOne(pack)}
										data-testid="home-pack-export-button"
									>
										<Download />{t('settings.home.share.export')}
									</Button>
								{/if}
								{#if pack.kind !== 'BuiltIn'}
									<Button
										size="sm"
										variant="ghost"
										aria-expanded={historyOf === pack.id}
										onclick={() => (historyOf = historyOf === pack.id ? null : pack.id)}
										data-testid="home-pack-history"
									>
										{t('settings.home.history')}
									</Button>
								{/if}
								{#if pack.kind === 'Installed'}
									<Button
										size="sm"
										variant="ghost"
										disabled={packBusy === pack.id}
										onclick={() => (uninstalling = pack.id)}
										data-testid="home-pack-uninstall"
									>
										<Trash2 />{t('settings.home.share.uninstall')}
									</Button>
								{/if}
							</div>
						</div>
						{#if pack.kind === 'Installed' && pack.source?.url}
							<p class="truncate px-3 pb-2 text-xs text-muted-foreground">
								{t('settings.home.share.source', { url: pack.source.url })}
							</p>
						{/if}
						{#if uninstalling === pack.id}
							<div
								class="flex flex-wrap items-center gap-2 border-t px-3 py-2 text-xs"
								role="alert"
							>
								{t('settings.home.share.uninstallConfirm', { title: pack.title })}
								<Button
									size="sm"
									variant="destructive"
									disabled={packBusy === pack.id}
									onclick={() => uninstall(pack)}
									data-testid="home-pack-uninstall-yes"
								>
									{t('settings.home.share.uninstall')}
								</Button>
								<Button size="sm" variant="ghost" onclick={() => (uninstalling = null)}>
									{t('common.cancel')}
								</Button>
							</div>
						{/if}
						{#if historyOf === pack.id}
							<div class="border-t">
								<PackHistory
									packId={pack.id}
									current={pack.currentVersion}
									readOnly={pack.kind !== 'Local'}
									onrestored={() =>
										void queryClient.invalidateQueries({ queryKey: packQueryKeys.all })}
								/>
							</div>
						{/if}
					</li>
				{/each}
			</ul>
			<div class="mt-4 border-t pt-4">
				<HomePackImport bind:request={importRequest} />
			</div>
		{/if}
	</div>
</Card>

{#if local}
	<HomePackExport bind:open={exporting} pack={local} />
{/if}
