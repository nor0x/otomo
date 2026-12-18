<script lang="ts">
	import { scrollable } from '#lib/components/ui/scrollable.ts';
	import { ExternalLink } from '@lucide/svelte';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import {
		aboutQueryKeys,
		filterPackages,
		getAbout,
		getLicense,
		type LicenseText,
		type ThirdPartyPackage
	} from '#lib/api/about.ts';
	import { ApiError } from '#lib/api/errors.ts';
	import {
		checkServerUpdate,
		getServerUpdate,
		serverUpdateQueryKey,
		type ServerUpdate
	} from '#lib/api/server-update.ts';
	import ServerUpdateCard from '#lib/components/settings/server-update-card.svelte';
	import { getBridge } from '#lib/native/index.ts';
	import Badge from '#lib/components/ui/badge.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import Card from '#lib/components/ui/card.svelte';
	import Input from '#lib/components/ui/input.svelte';
	import Label from '#lib/components/ui/label.svelte';
	import { t } from '#lib/i18n/t.ts';

	// About otomo (spec 20 ST-10): versions and build, and the generated list of third-party licenses. A license text
	// is loaded when its package is opened.

	const about = createQuery(() => ({ queryKey: aboutQueryKeys.about, queryFn: getAbout }));

	// Server updates (spec 25 §6.2): newer releases than this server runs, and how to update it.
	const queryClient = useQueryClient();
	const serverUpdate = createQuery(() => ({
		queryKey: serverUpdateQueryKey,
		queryFn: getServerUpdate
	}));
	let checking = $state(false);
	let checkError = $state<string | null>(null);

	async function checkNow() {
		checking = true;
		checkError = null;
		try {
			queryClient.setQueryData<ServerUpdate>(serverUpdateQueryKey, await checkServerUpdate());
		} catch (e) {
			checkError = t('serverUpdate.error.check', {
				detail: e instanceof ApiError ? (e.detail ?? e.title) : String(e)
			});
		} finally {
			checking = false;
		}
	}

	let search = $state('');
	let opened = $state<Record<string, LicenseText | 'loading' | { error: string }>>({});

	const packages = $derived(filterPackages(about.data?.licenses ?? [], search));

	function key(p: ThirdPartyPackage): string {
		return `${p.ecosystem}:${p.name}@${p.version}`;
	}

	async function toggle(p: ThirdPartyPackage) {
		const k = key(p);
		if (opened[k]) {
			opened = Object.fromEntries(Object.entries(opened).filter(([other]) => other !== k));
			return;
		}
		opened = { ...opened, [k]: 'loading' };
		try {
			const text = await getLicense(p);
			opened = { ...opened, [k]: text };
		} catch (e) {
			opened = {
				...opened,
				[k]: { error: e instanceof ApiError ? (e.detail ?? e.title) : String(e) }
			};
		}
	}

	const rows = $derived(
		about.data
			? [
					[t('about.version'), about.data.serverVersion],
					[t('about.commit'), about.data.commit ?? '—'],
					[t('about.apiVersion'), String(about.data.apiVersion)],
					[t('about.runtime'), about.data.runtime],
					[t('about.os'), `${about.data.operatingSystem} (${about.data.architecture})`],
					[t('about.database'), about.data.databaseProvider],
					[t('about.mode'), about.data.mode]
				]
			: []
	);
</script>

<div class="flex flex-col gap-6" data-testid="about-settings">
	<ServerUpdateCard
		state={serverUpdate.data}
		{checking}
		error={checkError}
		oncheck={() => void checkNow()}
		openExternal={(url: string) => void getBridge().openExternal(url)}
	/>
	<Card class="flex flex-col gap-4 p-5">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('about.title')}</h2>
			<p class="text-sm text-muted-foreground">{t('about.body')}</p>
		</div>
		{#if about.isError}
			<p role="alert" class="text-sm text-destructive">{about.error?.message}</p>
		{:else if about.data}
			<dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1.5 text-sm" data-testid="about-versions">
				{#each rows as [label, value] (label)}
					<dt class="text-muted-foreground">{label}</dt>
					<dd class="min-w-0 break-words">{value}</dd>
				{/each}
			</dl>
		{:else}
			<p class="text-sm text-muted-foreground">{t('common.loading')}</p>
		{/if}
	</Card>

	<Card class="flex flex-col gap-4 p-5">
		<div class="flex flex-col gap-1">
			<h2 class="text-base font-semibold">{t('about.licenses')}</h2>
			<p class="text-sm text-muted-foreground">
				{t('about.licensesBody', { count: String(about.data?.licenses.length ?? 0) })}
			</p>
		</div>
		<div class="flex flex-col gap-1.5">
			<Label for="license-search">{t('about.search')}</Label>
			<Input id="license-search" bind:value={search} data-testid="license-search" />
		</div>
		{#if about.data}
			{#if packages.length === 0}
				<p class="text-sm text-muted-foreground">{t('about.noMatch')}</p>
			{/if}
			<ul class="flex flex-col divide-y rounded-md border text-sm">
				{#each packages as p (key(p))}
					{@const state = opened[key(p)]}
					<li class="flex flex-col gap-2 px-3 py-2" data-testid="license-row" data-name={p.name}>
						<div class="flex flex-wrap items-center gap-x-2 gap-y-1">
							<span class="min-w-0 font-medium break-all">{p.name}</span>
							<span class="text-xs text-muted-foreground">{p.version}</span>
							<Badge class="bg-muted text-foreground">{p.license}</Badge>
							<span class="text-xs text-muted-foreground">{p.ecosystem}</span>
							<span class="ml-auto flex items-center gap-1">
								<a
									href={p.url}
									target="_blank"
									rel="noopener noreferrer"
									class="inline-flex size-8 items-center justify-center rounded-md hover:bg-muted"
									aria-label={t('about.projectOf', { name: p.name })}
								>
									<ExternalLink class="size-4" />
								</a>
								{#if p.hasText}
									<Button
										size="sm"
										variant="ghost"
										onclick={() => toggle(p)}
										aria-expanded={state !== undefined}
										data-testid="license-toggle"
									>
										{state ? t('about.hideLicense') : t('about.showLicense')}
									</Button>
								{/if}
							</span>
						</div>
						{#if state === 'loading'}
							<p class="text-xs text-muted-foreground">{t('common.loading')}</p>
						{:else if state && 'error' in state}
							<p role="alert" class="text-xs text-destructive">{state.error}</p>
						{:else if state}
							{#if state.copyright}
								<p class="text-xs text-muted-foreground">{state.copyright}</p>
							{/if}
							<pre
								{@attach scrollable}
								class="max-h-72 overflow-auto rounded-md bg-muted p-3 text-xs whitespace-pre-wrap"
								data-testid="license-text">{state.text}</pre>
						{/if}
					</li>
				{/each}
			</ul>
		{/if}
	</Card>
</div>
