<script lang="ts">
	import { createInfiniteQuery } from '@tanstack/svelte-query';
	import { Search } from '@lucide/svelte';
	import { getConnection } from '#lib/api/client.ts';
	import {
		galleryQueryKeys,
		getGallery,
		type Gallery,
		type GalleryEntry,
		type PackOrigin
	} from '#lib/api/home-packs.ts';
	import Button from '#lib/components/ui/button.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import { loadAssets, revokeAssets } from '#lib/home/assets.ts';
	import { t } from '#lib/i18n/t.ts';
	import { cn } from '#lib/utils.ts';
	import HomePackImport from './home-pack-import.svelte';

	// The Gallery tab (spec 26 §6.9): the entries of the server's gallery indexes. The server reads the indexes and the
	// preview images, so the browser never contacts a gallery host. Install previews the entry's pack (a dry run) here,
	// then installs it with the index's SHA-256.

	let search = $state('');
	let q = $state('');
	let tag = $state<string | null>(null);
	let request = $state<PackOrigin | null>(null);

	// Search as one types, after a pause.
	$effect(() => {
		const value = search.trim();
		const timer = setTimeout(() => (q = value), 300);
		return () => clearTimeout(timer);
	});

	const gallery = createInfiniteQuery(() => ({
		queryKey: galleryQueryKeys.pages(q, tag),
		queryFn: ({ pageParam }: { pageParam: string | undefined }) =>
			getGallery({ q, tag, cursor: pageParam }),
		initialPageParam: undefined as string | undefined,
		getNextPageParam: (page: Gallery) => page.nextCursor ?? undefined,
		placeholderData: (previous) => previous
	}));
	const first = $derived(gallery.data?.pages[0]);
	const entries = $derived(gallery.data?.pages.flatMap((p) => p.items) ?? []);
	const failed = $derived(first?.indexes.filter((i) => i.error) ?? []);

	// Preview images: object URLs in the native apps, which cannot send the session cookie.
	let previews = $state<ReadonlyMap<string, string>>(new Map());
	$effect(() => {
		const paths = entries.flatMap((e) => e.previews.slice(0, 1));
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

	function install(entry: GalleryEntry) {
		request = { gallery: { indexUrl: entry.indexUrl, key: entry.key } };
	}

	function action(entry: GalleryEntry): string {
		if (entry.updateAvailable) return t('settings.home.share.updateTo', { version: entry.version });
		return t('settings.home.gallery.install');
	}
</script>

<div class="flex flex-col gap-4" data-testid="home-gallery">
	<HomePackImport bind:request sources={false} />

	<div class="flex flex-wrap items-center gap-2">
		<div class="relative min-w-60 flex-1">
			<Search
				class="pointer-events-none absolute top-1/2 left-2.5 size-4 -translate-y-1/2 text-muted-foreground"
			/>
			<Input
				type="search"
				class="pl-8"
				bind:value={search}
				placeholder={t('settings.home.gallery.search')}
				aria-label={t('settings.home.gallery.search')}
				data-testid="home-gallery-search"
			/>
		</div>
	</div>
	{#if first && first.tags.length > 0}
		<div class="flex flex-wrap gap-1.5" role="group" aria-label={t('settings.home.gallery.tags')}>
			{#each first.tags as value (value)}
				<button
					type="button"
					aria-pressed={tag === value}
					class={cn(
						'rounded-full border px-2.5 py-0.5 text-xs',
						tag === value
							? 'border-primary bg-primary text-primary-foreground'
							: 'text-muted-foreground hover:text-foreground'
					)}
					onclick={() => (tag = tag === value ? null : value)}
				>
					{value}
				</button>
			{/each}
		</div>
	{/if}

	{#each failed as index (index.url)}
		<p class="text-xs text-muted-foreground" role="status" data-testid="home-gallery-index-error">
			{t('settings.home.gallery.indexError', { url: index.url, error: index.error ?? '' })}
		</p>
	{/each}

	{#if gallery.isPending}
		<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
	{:else if gallery.isError}
		<p class="text-sm text-destructive" role="alert">{gallery.error.message}</p>
	{:else if entries.length === 0}
		<p class="text-sm text-muted-foreground" data-testid="home-gallery-empty">
			{q || tag ? t('settings.home.gallery.noMatch') : t('settings.home.gallery.empty')}
		</p>
	{:else}
		<ul class="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
			{#each entries as entry (`${entry.indexUrl} ${entry.key}`)}
				{@const preview = entry.previews[0] ? previews.get(entry.previews[0]) : undefined}
				<li
					class="flex flex-col overflow-hidden rounded-lg border"
					data-testid="home-gallery-entry"
					data-key={entry.key}
				>
					<div class="flex aspect-video items-center justify-center bg-muted">
						{#if preview}
							<img src={preview} alt="" class="size-full object-cover" loading="lazy" />
						{:else}
							<span class="text-xs text-muted-foreground">{entry.title}</span>
						{/if}
					</div>
					<div class="flex flex-1 flex-col gap-2 p-3">
						<div class="flex items-start justify-between gap-2">
							<div class="min-w-0">
								<h3 class="truncate text-sm font-medium">{entry.title}</h3>
								<p class="truncate text-xs text-muted-foreground">
									{t('settings.home.gallery.byline', {
										author: entry.author.name ?? entry.author.id,
										version: entry.version
									})}
								</p>
							</div>
							{#if entry.installedVersion && !entry.updateAvailable}
								<span
									class="shrink-0 rounded bg-muted px-1.5 text-[11px] text-muted-foreground"
									data-testid="home-gallery-installed"
								>
									{t('settings.home.gallery.installed')}
								</span>
							{/if}
						</div>
						{#if entry.description}
							<p class="line-clamp-3 text-xs text-muted-foreground">{entry.description}</p>
						{/if}
						{#if entry.designs.length > 0}
							<p class="text-xs text-muted-foreground">
								{t('settings.home.gallery.designs', { names: entry.designs.join(', ') })}
							</p>
						{/if}
						<div class="mt-auto flex flex-wrap items-center gap-2 pt-1">
							{#if !entry.supported}
								<p class="text-xs text-muted-foreground" data-testid="home-gallery-unsupported">
									{t('settings.home.gallery.unsupported')}
								</p>
							{:else if !entry.installedVersion || entry.updateAvailable}
								<Button
									size="sm"
									onclick={() => install(entry)}
									aria-label={`${action(entry)}: ${entry.title}`}
									data-testid="home-gallery-install"
								>
									{action(entry)}
								</Button>
							{/if}
						</div>
					</div>
				</li>
			{/each}
		</ul>
		{#if gallery.hasNextPage}
			<Button
				variant="outline"
				size="sm"
				class="self-center"
				disabled={gallery.isFetchingNextPage}
				onclick={() => void gallery.fetchNextPage()}
			>
				{t('settings.home.gallery.more')}
			</Button>
		{/if}
	{/if}
</div>
