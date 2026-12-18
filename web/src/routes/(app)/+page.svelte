<script lang="ts">
	import { onDestroy } from 'svelte';
	import { MediaQuery } from 'svelte/reactivity';
	import { goto } from '$app/navigation';
	import { page } from '$app/state';
	import { createQuery, useQueryClient } from '@tanstack/svelte-query';
	import { toast } from 'svelte-sonner';
	import {
		getHomeCatalog,
		homeQueryKeys,
		resolveDesign,
		type ResolvedDesign
	} from '#lib/api/home.ts';
	import type { InputRequest } from '#lib/api/inputs.ts';
	import ConnectionIndicator from '#lib/components/common/connection-indicator.svelte';
	import ApprovalDialog from '#lib/components/home-surface/approval-dialog.svelte';
	import ExternalLinkDialog from '#lib/components/home-surface/external-link-dialog.svelte';
	import HomeGrid from '#lib/components/home-surface/home-grid.svelte';
	import HomeTemplate from '#lib/components/home-surface/home-template.svelte';
	import HomeSurface from '#lib/components/home-surface/home-surface.svelte';
	import Button from '#lib/components/ui/button.svelte';
	import {
		chooseDesign,
		defaultDesign,
		DesignError,
		parseGridLayout,
		roomLayout,
		type GridLayout
	} from '#lib/home/design.ts';
	import { setApprovalGuard } from '#lib/home/guard.ts';
	import { homePreference } from '#lib/home/preference.svelte.ts';
	import type { TemplateAllowList } from '#lib/home/sanitize.ts';
	import { setDesignContext, type ScriptBlockInfo } from '#lib/home/block-context.ts';
	import { HomeDataClient, setHomeData } from '#lib/home/data.svelte.ts';
	import { setIntentHost } from '#lib/home/intents.ts';
	import { RoomData, setRoomData } from '#lib/home/room-data.svelte.ts';
	import { safeMode } from '#lib/home/safe-mode.svelte.ts';
	import { useHub } from '#lib/realtime/hub.svelte.ts';
	import { t } from '#lib/i18n/t.ts';
	import type { PageProps } from './$types';

	// The home page (spec 26 §6.1): the design of the `home` preference in the home surface. Room (the room and the
	// board, spec 23 §7.2 and spec 20 §4.1) is the default, safe mode's design and the fallback when a design cannot
	// be shown; it is built into the client so that none of these depend on a pack. The banners and the connection
	// indicator are outside the surface (D70).

	let { data }: PageProps = $props();
	const hub = useHub();
	const queryClient = useQueryClient();
	const room = setRoomData(new RoomData(hub, queryClient));
	const homeData = setHomeData(new HomeDataClient(hub));
	setDesignContext({
		get ref() {
			return shown?.ref;
		},
		get assets() {
			return shown?.assets ?? {};
		},
		get scriptBlocks() {
			return (shown?.scriptBlocks ?? {}) as Record<string, ScriptBlockInfo>;
		},
		get theme() {
			const theme = shown?.theme;
			return theme
				? { scheme: theme.scheme, light: theme.light ?? {}, dark: theme.dark ?? {} }
				: null;
		}
	});

	// What blocks may ask for (spec 26 §6.6): routes, a prefilled composer, and dialogs or toasts outside the surface.
	setIntentHost({
		agents: () => room.agents,
		goto: (path) => void goto(path),
		openUrl: (url) => (externalUrl = url),
		copy: (text) =>
			toast(t('home.intent.copyTitle'), {
				description: text.length > 120 ? `${text.slice(0, 120)}…` : text,
				action: {
					label: t('home.intent.copy'),
					onClick: () => void navigator.clipboard.writeText(text)
				}
			}),
		notify: (text) => toast(text)
	});

	// Approvals inside a themed or templated surface go through a dialog outside it (spec 26 §6.6); external links
	// ask first.
	let approval = $state<{ request: InputRequest; agentName: string } | null>(null);
	let externalUrl = $state<string | null>(null);
	setApprovalGuard({
		get guarded() {
			return view.kind === 'template' || (view.kind === 'grid' && view.design.css.trim() !== '');
		},
		open: (request, agentName) => (approval = { request, agentName })
	});

	const phone = new MediaQuery('max-width: 639.98px');
	const choice = $derived(
		chooseDesign({
			preference: homePreference.value,
			phone: phone.current,
			safe: safeMode.on,
			search: page.url.searchParams
		})
	);
	const builtInRoom = $derived(choice.ref === defaultDesign && choice.version === null);

	// Room needs no request; any other design is resolved by the server (tokens, fonts, sanitized CSS).
	const design = createQuery(() => ({
		queryKey: homeQueryKeys.design(choice.ref, choice.version),
		queryFn: () => resolveDesign(choice.ref, choice.version),
		enabled: !builtInRoom,
		retry: 1
	}));

	// The allow-list for template output; templates wait for it.
	const catalog = createQuery(() => ({
		queryKey: homeQueryKeys.catalog,
		queryFn: getHomeCatalog,
		enabled: !builtInRoom && (design.data?.layout as { kind?: string } | null)?.kind === 'template',
		staleTime: Infinity
	}));

	let renderError = $state<string | null>(null);
	$effect(() => {
		void choice.ref;
		renderError = null;
	});

	type View =
		| { kind: 'room'; failure: string | null }
		| { kind: 'grid'; design: ResolvedDesign; layout: GridLayout }
		| { kind: 'template'; design: ResolvedDesign; source: string; allowList: TemplateAllowList }
		| { kind: 'loading' };

	const view = $derived.by((): View => {
		if (builtInRoom) return { kind: 'room', failure: null };
		if (renderError) return { kind: 'room', failure: renderError };
		if (design.isError) return { kind: 'room', failure: design.error.message };
		if (!design.data) return { kind: 'loading' };
		const resolved = design.data;
		const layoutKind = (resolved.layout as { kind?: string } | null)?.kind;
		if (layoutKind === 'template') {
			if (catalog.isError) return { kind: 'room', failure: catalog.error.message };
			if (!catalog.data) return { kind: 'loading' };
			if (!resolved.template) return { kind: 'room', failure: t('home.fallback.noTemplate') };
			return {
				kind: 'template',
				design: resolved,
				source: resolved.template,
				allowList: catalog.data.allowList as TemplateAllowList
			};
		}
		try {
			const layout = parseGridLayout(resolved.layout);
			if (phone.current && layout.phone === 'fallback') return { kind: 'room', failure: null };
			return { kind: 'grid', design: resolved, layout };
		} catch (error) {
			return {
				kind: 'room',
				failure: error instanceof DesignError ? error.message : String(error)
			};
		}
	});

	// The design on screen, for the blocks' design context above.
	const shown = $derived(view.kind === 'grid' || view.kind === 'template' ? view.design : null);

	const previewTitle = $derived(design.data?.title ?? choice.ref);

	const offs = [
		hub.on('home.pack.updated', () => {
			void queryClient.invalidateQueries({ queryKey: ['home', 'design'] });
		})
	];
	onDestroy(() => {
		room.dispose();
		homeData.dispose();
		offs.forEach((off) => off());
	});

	const engine = $derived(room.status.data?.sandboxEngine);

	function leaveSafeMode() {
		safeMode.set(false);
		if (page.url.searchParams.has('safe')) void goto('/', { replaceState: true });
	}

	async function useRoom() {
		await homePreference.setDesign(null).catch(() => {});
	}

	async function usePreview() {
		await homePreference.setDesign(choice.ref).catch(() => {});
		await goto('/');
	}
</script>

<svelte:head><title>{t('nav.room')} · otomo</title></svelte:head>

{#if choice.source === 'preview'}
	<div
		class="flex flex-wrap items-center justify-between gap-2 border-b bg-muted px-4 py-2 text-sm"
		role="status"
		data-testid="home-preview-bar"
	>
		<span>{t('home.preview.title', { title: previewTitle })}</span>
		<span class="flex gap-2">
			<Button size="sm" onclick={usePreview} disabled={view.kind !== 'grid'}>
				{t('home.preview.use')}
			</Button>
			<Button size="sm" variant="ghost" href="/">{t('home.preview.close')}</Button>
		</span>
	</div>
{:else if choice.source === 'safe'}
	<div
		class="flex flex-wrap items-center justify-between gap-2 border-b bg-muted px-4 py-2 text-sm"
		role="status"
		data-testid="home-safe-bar"
	>
		<span>{t('home.safe.title')}</span>
		<Button size="sm" variant="ghost" onclick={leaveSafeMode}>{t('home.safe.leave')}</Button>
	</div>
{/if}

{#if view.kind === 'room' && view.failure}
	<div
		class="flex flex-wrap items-center justify-between gap-2 border-b border-destructive/40 bg-destructive/10 px-4 py-2 text-sm"
		role="alert"
		data-testid="home-fallback"
	>
		<span>{t('home.fallback.title', { reason: view.failure })}</span>
		{#if choice.source === 'chosen'}
			<Button size="sm" variant="outline" onclick={useRoom}>{t('home.fallback.useRoom')}</Button>
		{/if}
	</div>
{/if}

{#if view.kind === 'grid'}
	<HomeSurface theme={view.design.theme} css={view.design.css}>
		<svelte:boundary
			onerror={(error) => (renderError = error instanceof Error ? error.message : String(error))}
		>
			<div class="p-4 sm:p-6">
				<HomeGrid layout={view.layout} phone={phone.current} />
			</div>
		</svelte:boundary>
	</HomeSurface>
{:else if view.kind === 'template'}
	<HomeSurface theme={view.design.theme} css={view.design.css}>
		<svelte:boundary
			onerror={(error) => (renderError = error instanceof Error ? error.message : String(error))}
		>
			<div class="p-4 sm:p-6">
				<HomeTemplate
					source={view.source}
					options={(view.design.options ?? {}) as Record<string, unknown>}
					allowList={view.allowList}
					assets={view.design.assets}
					onerror={(reason: string) => (renderError = reason)}
					onexternal={(url: string) => (externalUrl = url)}
				/>
			</div>
		</svelte:boundary>
	</HomeSurface>
{:else if view.kind === 'room'}
	<HomeSurface theme={null}>
		<div class="p-4 sm:p-6">
			<HomeGrid layout={roomLayout} phone={phone.current} />
		</div>
	</HomeSurface>
{:else}
	<div class="min-h-40" aria-busy="true" data-testid="home-loading"></div>
{/if}

<div
	class="mx-auto flex max-w-6xl flex-wrap items-center justify-between gap-2 px-5 pb-4 text-xs text-muted-foreground sm:px-7"
>
	<span class="flex flex-wrap gap-x-3">
		<span data-testid="server-version">
			{t('overview.server', {
				version: data.meta?.serverVersion ?? '',
				mode: data.meta?.mode ?? ''
			})}
		</span>
		{#if engine}
			<span data-testid="sandbox-engine" data-status={engine.status}>
				{t('overview.engine', { provider: engine.provider, status: engine.status })}
			</span>
		{/if}
	</span>
	<ConnectionIndicator status={hub.status} />
</div>

<ApprovalDialog
	bind:request={
		() => approval?.request ?? null, (value) => (!value ? (approval = null) : undefined)
	}
	agentName={approval?.agentName ?? ''}
/>
<ExternalLinkDialog bind:url={externalUrl} />
