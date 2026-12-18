<script lang="ts">
	import { RotateCcw, TriangleAlert } from '@lucide/svelte';
	import { onDestroy, untrack } from 'svelte';
	import { getConnection } from '#lib/api/client.ts';
	import {
		fetchHome,
		getBlockStorage,
		homeScopes,
		setBlockStorage,
		type HomeScope
	} from '#lib/api/home.ts';
	import Button from '#lib/components/ui/button.svelte';
	import { designContext } from '#lib/home/block-context.ts';
	import { homeDataContext } from '#lib/home/data.svelte.ts';
	import { intentHost, IntentError, runIntent } from '#lib/home/intents.ts';
	import { getLocale } from '#lib/i18n/locale.ts';
	import { t } from '#lib/i18n/t.ts';
	import BlockNote from './block-note.svelte';
	import { watchLongTasks } from './long-tasks.ts';
	import { scriptBudget } from './screen-budget.svelte.ts';

	// A script block (spec 26 §5.6): the block's HTML in `<iframe sandbox="allow-scripts">` (an opaque origin, no
	// network, no popups, no navigation), talking to this host through postMessage. It gets only the scopes its
	// manifest declares, may ask only for the intents it declares, and reads assets and storage through the host.
	// At most 8 frames load at once; a frame that does not say `ready` in 10 s, or blocks the page for more than 2 s,
	// is unloaded with an error and "Reload block".

	let {
		options = {},
		type,
		id = type
	}: { options?: Record<string, unknown>; type: string; id?: string } = $props();

	const design = designContext();
	const home = homeDataContext();
	const intents = intentHost();
	const info = $derived(design.scriptBlocks?.[type]);
	const scopes = $derived(
		(info?.data ?? []).filter((s): s is HomeScope => (homeScopes as readonly string[]).includes(s))
	);
	const instance = $derived(`${design.ref ?? ''}/${id}`);
	const frameName = `home-script-${crypto.randomUUID()}`;
	const holder = Symbol('script');

	let element = $state<HTMLElement>();
	let frame = $state<HTMLIFrameElement>();
	let inView = $state(false);
	let tabShown = $state(typeof document === 'undefined' || document.visibilityState === 'visible');
	let loaded = $state(false);
	let ready = $state(false);
	let failure = $state<string | null>(null);
	let srcdoc = $state<string | null>(null);
	let height = $state<number | null>(null);
	let dark = $state(isDark());
	const visible = $derived(inView && tabShown);
	const usesToken = !!getConnection().token;

	function isDark() {
		return typeof document !== 'undefined' && document.documentElement.classList.contains('dark');
	}

	$effect(() => {
		if (!info) return;
		return home.use(scopes);
	});

	$effect(() => {
		const node = element;
		if (!node || typeof IntersectionObserver === 'undefined') {
			inView = true;
			return;
		}
		const observer = new IntersectionObserver(
			(entries) => (inView = entries.some((e) => e.isIntersecting))
		);
		observer.observe(node);
		return () => observer.disconnect();
	});
	const onVisibility = () => (tabShown = document.visibilityState === 'visible');
	document.addEventListener('visibilitychange', onVisibility);
	const schemeObserver = new MutationObserver(() => (dark = isDark()));
	schemeObserver.observe(document.documentElement, {
		attributes: true,
		attributeFilter: ['class']
	});

	// Load while visible and a slot is free; unload after 30 s out of view.
	let unloadTimer: ReturnType<typeof setTimeout> | undefined;
	$effect(() => {
		if (!info || failure) return;
		if (visible) {
			clearTimeout(unloadTimer);
			if (loaded) return;
			if (untrack(() => scriptBudget.acquire(holder))) loaded = true;
			else void scriptBudget.holders.length;
		} else if (loaded) {
			unloadTimer = setTimeout(unload, 30_000);
		}
	});

	function unload() {
		loaded = false;
		ready = false;
		srcdoc = null;
		scriptBudget.release(holder);
	}

	// Native apps load the frame document with the bearer token and show it as srcdoc (same sandbox).
	$effect(() => {
		if (!loaded || !info || !usesToken || srcdoc !== null) return;
		void fetchHome(info.frameUrl)
			.then((response) => response.text())
			.then((text) => (srcdoc = text))
			.catch((error: unknown) => fail(String(error)));
	});

	// A block that is not ready in 10 s fails.
	$effect(() => {
		if (!loaded || ready || failure) return;
		const timer = setTimeout(() => fail(t('home.script.notReady')), 10_000);
		return () => clearTimeout(timer);
	});

	function fail(reason: string) {
		failure = reason;
		unload();
	}

	function reload() {
		failure = null;
	}

	function post(message: Record<string, unknown>, transfer: Transferable[] = []) {
		frame?.contentWindow?.postMessage({ ...message, otomo: 1 }, '*', transfer);
	}

	const scheme = $derived(
		design.theme?.scheme === 'light' || design.theme?.scheme === 'dark'
			? design.theme.scheme
			: dark
				? 'dark'
				: 'light'
	);
	const tokens = $derived(design.theme ? { ...design.theme[scheme] } : {});

	function dataOf(): Record<string, unknown> {
		const all = $state.snapshot(home.data) as Record<string, unknown>;
		return Object.fromEntries(scopes.map((scope) => [scope, all[scope] ?? null]));
	}

	// Data: each declared scope, at most 4 times a second. `lastSent` is not reactive: what was last sent per scope.
	// eslint-disable-next-line svelte/prefer-svelte-reactivity
	const lastSent = new Map<string, string>();
	$effect(() => {
		if (!ready) return;
		const data = dataOf();
		const timer = setTimeout(() => {
			for (const [scope, value] of Object.entries(data)) {
				const json = JSON.stringify(value);
				if (lastSent.get(scope) === json) continue;
				lastSent.set(scope, json);
				post({ type: 'data', scope, value });
			}
		}, 250);
		return () => clearTimeout(timer);
	});

	$effect(() => {
		if (ready) post({ type: 'theme', tokens, scheme });
	});
	$effect(() => {
		if (ready) post({ type: 'visibility', visible });
	});

	let lastNotify = 0;

	async function handle(message: Record<string, unknown>) {
		const block = info;
		if (!block) return;
		const requestId = typeof message.requestId === 'string' ? message.requestId : '';
		const refuse = (error: string) => post({ type: 'result', requestId, ok: false, error });
		switch (message.type) {
			case 'ready': {
				ready = true;
				lastSent.clear();
				const data = dataOf();
				for (const [scope, value] of Object.entries(data))
					lastSent.set(scope, JSON.stringify(value));
				const rect = element?.getBoundingClientRect();
				post({
					type: 'init',
					instanceId: instance,
					options: $state.snapshot(options),
					data,
					tokens,
					scheme,
					locale: getLocale(),
					reducedMotion: matchMedia('(prefers-reduced-motion: reduce)').matches,
					size: { width: Math.round(rect?.width ?? 0), height: Math.round(rect?.height ?? 0) }
				});
				return;
			}
			case 'resize': {
				const value = Number(message.height);
				if (Number.isFinite(value)) height = Math.min(4000, Math.max(0, Math.round(value)));
				return;
			}
			case 'asset': {
				const path = typeof message.path === 'string' ? message.path : '';
				const url = path.startsWith('assets/') ? block.assets[path] : undefined;
				if (!url) return refuse('asset_not_found');
				try {
					const response = await fetchHome(url);
					const bytes = await response.arrayBuffer();
					post(
						{
							type: 'asset',
							requestId,
							path,
							mediaType: response.headers.get('content-type') ?? 'application/octet-stream',
							bytes
						},
						[bytes]
					);
				} catch {
					refuse('asset_failed');
				}
				return;
			}
			case 'storage.get':
			case 'storage.set': {
				if (!block.storage) return refuse('storage_not_declared');
				try {
					if (message.type === 'storage.get') {
						post({ type: 'storage', requestId, value: await getBlockStorage(instance) });
					} else {
						const json = JSON.stringify(message.value ?? null);
						if (new TextEncoder().encode(json).length > 64 * 1024)
							return refuse('storage_too_large');
						await setBlockStorage(instance, JSON.parse(json));
						post({ type: 'result', requestId, ok: true });
					}
				} catch {
					refuse('storage_failed');
				}
				return;
			}
			case 'intent': {
				const name = typeof message.intent === 'string' ? message.intent : '';
				if (!block.intents.includes(name)) return refuse('intent_not_declared');
				if (!intents) return refuse('intent_unavailable');
				if (name === 'notify') {
					if (Date.now() - lastNotify < 10_000) return refuse('rate_limited');
					lastNotify = Date.now();
				}
				try {
					runIntent(name, message.args, {
						...intents,
						notify: (text) => intents.notify(`${block.title}: ${text}`)
					});
					post({ type: 'result', requestId, ok: true });
				} catch (error) {
					refuse(error instanceof IntentError ? error.code : 'intent_failed');
				}
				return;
			}
		}
	}

	function onMessage(event: MessageEvent) {
		// Only this block's own frame, and only protocol messages.
		if (!frame || event.source !== frame.contentWindow) return;
		const data: unknown = event.data;
		if (data === null || typeof data !== 'object' || (data as { otomo?: unknown }).otomo !== 1)
			return;
		void handle(data as Record<string, unknown>);
	}
	window.addEventListener('message', onMessage);
	const stopWatching = watchLongTasks(frameName, () => fail(t('home.script.tooSlow')));

	onDestroy(() => {
		window.removeEventListener('message', onMessage);
		document.removeEventListener('visibilitychange', onVisibility);
		schemeObserver.disconnect();
		stopWatching();
		clearTimeout(unloadTimer);
		scriptBudget.release(holder);
	});
</script>

<div
	bind:this={element}
	class={[
		'relative flex min-h-16 flex-1 flex-col overflow-hidden',
		info?.background === 'theme' && 'bg-surface'
	]}
	data-testid="home-script"
	data-ref={info?.ref}
	data-state={failure ? 'failed' : ready ? 'ready' : loaded ? 'loading' : 'idle'}
>
	{#if !info}
		<BlockNote kind="notFound">{t('home.script.notFound', { type })}</BlockNote>
	{:else if failure}
		<div
			class="flex flex-col items-start gap-2 text-sm"
			role="alert"
			data-testid="home-script-error"
		>
			<span class="flex items-center gap-1 text-destructive">
				<TriangleAlert class="size-4" />{failure}
			</span>
			<Button size="sm" variant="outline" onclick={reload}>
				<RotateCcw />{t('home.script.reload')}
			</Button>
		</div>
	{:else if loaded && (!usesToken || srcdoc !== null)}
		<iframe
			bind:this={frame}
			name={frameName}
			title={info.title}
			sandbox="allow-scripts"
			referrerpolicy="no-referrer"
			src={usesToken ? undefined : `${getConnection().baseUrl}${info.frameUrl}`}
			srcdoc={usesToken ? srcdoc : undefined}
			class="w-full flex-1 border-0 bg-transparent"
			style:height={height === null ? undefined : `${height}px`}
			style:min-height={height === null ? '4rem' : undefined}
			data-testid="home-script-frame"
		></iframe>
	{:else if visible && !loaded}
		<BlockNote kind="loading">{t('home.script.waiting')}</BlockNote>
	{/if}
</div>
